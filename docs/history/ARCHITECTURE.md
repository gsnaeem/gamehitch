# GameBench — Architecture & MVP Plan

Windows auto-benchmarking and settings optimiser. Closed loop: **apply config → run → measure with PresentMon → diagnose bottleneck → adjust only what relieves it**, capped at 5 measured runs.

> **Implementation status:** the shipped app took a different direction from this design: instead of launching games and auto-tuning them (Tiers 1–3 below), it is a **one-hotkey recorder + analyser** — record a whole session, then explore FPS / frame-time / CPU-vs-GPU / stutter charts and compare recordings. See the repo [README](../../README.md). The solver (§5) survives as the engine behind the model-based *settings suggestions*; the rest of this document (tiers, auto-tuning loop, roadmap) is retained as design history.

Companion files (real, tested):

| File | What it is |
|---|---|
| [`schemas/game-profile.v1.schema.json`](../../schemas/game-profile.v1.schema.json) | JSON Schema (2020-12) for `GameProfile` — deliverable 4 |
| [`profiles/ue-generic.json`](../../profiles/ue-generic.json) | Example profile: generic Unreal `GameUserSettings.ini` adapter. Validates against the schema |
| [`prototype/solver_sim.py`](prototype/solver_sim.py) | Runnable reference of the solver in §5 against a synthetic game with a *deliberately mis-authored* profile |
| [`prototype/oracle_eval.py`](prototype/oracle_eval.py) | Scores the solver against an exhaustive-search oracle (needs numpy) |
| [`schemas/test_schema.py`](../../schemas/test_schema.py) | Validates the example and proves the anti-cheat rules reject bad profiles (needs `jsonschema`) |

## 0. Decisions in one screen

1. **C# / .NET 10 + WPF**, PresentMon as a pinned child process writing CSV. No Rust/Tauri.
2. **The solver is a pure library** (no I/O). It consumes parsed frame rows and returns the next config. That makes the hardest part of the product unit-testable by replaying CSV files and by running it against a fake game — no GPU needed in CI.
3. **Measure uncapped, cap last.** V-Sync / limiters hide headroom. `GPUBusy` also reveals potential FPS *even when capped* (`1000 / mean(GPUBusy)`), which is the main reason to use PresentMon 2.x instead of just frame times.
4. **Safety is enforced at the executor boundary, not in the UI.** Tier 1 and Tier 3 executors only accept an `AuthorizedPlan` token that the `SafetyGate` mints. Any anti-cheat evidence — including *unknown* — makes minting impossible for those tiers. Allow-list, not deny-list.
5. **Profile authoring is the real bottleneck of the product, not code.** Plan for it (schema, tooling, verification metadata) from M1.

---

## 1. Tech stack

**Recommendation: C# / .NET 10 (LTS), WPF + WPF-UI (Fluent theme), CommunityToolkit.Mvvm, SQLite (`Microsoft.Data.Sqlite`), CsWin32 for Win32/COM.**

Why this and not Rust + Tauri:

| Concern | C#/.NET + WPF | Rust + Tauri + React |
|---|---|---|
| Display APIs (`QueryDisplayConfig`, `EnumDisplaySettingsEx`), DXGI, registry, WMI, WinRT `PackageManager` (Game Pass) | First-class; CsWin32 generates type-safe P/Invoke; WinRT projections built in | `windows-rs` works but WMI/WinRT ergonomics are worse |
| Parsing VDF / JSON / INI / XML | Mature libs (`ValveKeyValue`, `System.Text.Json`, `System.Xml`) | Fine, fewer VDF options |
| PresentMon integration | `Process` + CSV tail | Identical (`std::process`) |
| UI | Native, ~60 MB idle | WebView2 ≈ same footprint, plus a JS toolchain and an IPC boundary for every call |
| Single-team velocity for a Windows-only app | High | Two languages for a Windows-only product |

WinUI 3 is fine but its unpackaged-deployment story is still fussier than WPF. Re-evaluate only if Fluent visuals become a requirement; the UI is a thin MVVM layer over `GameBench.Engine`, so the swap is cheap.

### How it talks to PresentMon

**MVP: spawn the PresentMon 2.x console app, write CSV, parse it.** Ship a pinned binary in `tools/PresentMon/` (MIT licensed — include the license).

```
PresentMon.exe --process_name <exe> --session_name gb_<guid> --output_file <run>.csv \
               --timed <sec> --terminate_after_timed --stop_existing_session --no_console_stats
```

- A **unique `--session_name`** per run avoids colliding with other ETW consumers (CapFrameX, Intel's overlay, a second GameBench).
- **ETW needs elevation or membership of "Performance Log Users".** Do *not* run the whole app elevated. The installer (already elevated) adds the user to that group; fallback is a tiny elevated `GameBench.Capture.exe` helper over a named pipe.
- **Header-sniffing CSV mapper.** PresentMon 2.x renamed columns (`FrameTime`, `CPUBusy`, `GPUBusy`, …); `--v1_metrics` restores legacy ones such as `MsBetweenPresents`. The parser maps either schema onto one internal `FrameRow` and refuses to run if required columns are missing.
- **Later:** the PresentMon 2.x service + `PresentMonAPI2` for live streaming and GPU clock/power/temperature (throttle detection). Not needed to ship M1–M2.
- **Fallbacks if `GPUBusy` is absent/zero on some driver stack** (hybrid laptops): PDH counters `\GPU Engine(pid_*_engtype_3D)\Utilization Percentage` and `\GPU Process Memory(*)\Dedicated Usage` — both out-of-process.

> ⚠️ PresentMon flag names and CSV column names above are from memory of the 2.x docs. **M1 week 1 spike: run `PresentMon.exe --help` on the pinned build and capture a CSV on NVIDIA, AMD and Intel**, then freeze the mapper against real headers.

---

## 2. System architecture

```mermaid
flowchart TB
  subgraph UI["UI layer (WPF, MVVM)"]
    LIB[Library view] --- WIZ[Optimize wizard<br/>mode: Visuals / Performance] --- RES[Results · diff · revert]
  end

  subgraph ORCH["GameBench.Engine"]
    SM[Session state machine<br/>persisted per game]
    GATE{{SafetyGate<br/>mints AuthorizedPlan}}
    T1[Tier 1 executor<br/>autonomous]
    T2[Tier 2 executor<br/>assisted · AC-safe]
    T3[Tier 3 executor<br/>vision plugin]
    LAUNCH[Launcher<br/>exe · steam:// · epic:// · AUMID]
  end

  subgraph SOLVE["GameBench.Solver (pure, no I/O)"]
    SUM[Summarizer<br/>avg · 1% low · GPU/CPU ratio]
    CLS[Bottleneck classifier]
    MODEL[Cost model<br/>nearest-anchor, GPUBusy-calibrated]
    PLAN[Planner<br/>coarse preset search + greedy knapsack]
  end

  subgraph DATA["Inputs"]
    SCAN[Game Scanner<br/>Steam · Epic · GOG · Xbox · heuristic]
    WATCH[Library Watcher<br/>FileSystemWatcher + reconcile]
    AC[AntiCheat + Engine detector]
    HW[Hardware / Display profiler<br/>QueryDisplayConfig · DXGI]
    PROF[Profile Engine<br/>repo · schema validate · adapters · backup/restore]
  end

  PM[PresentMon Collector<br/>child process · CSV tail · PDH extras]
  DB[(SQLite: games · runs · configs · CSVs)]

  WATCH --> SCAN --> AC --> DB
  SCAN --> PROF
  HW --> SM
  UI <--> SM
  SM --> GATE --> T1 & T2 & T3
  T1 & T2 & T3 --> PROF
  T1 & T2 & T3 --> LAUNCH --> GAME([Game process])
  GAME -. ETW events, no injection .-> PM
  PM --> SUM --> CLS --> PLAN
  MODEL <--> PLAN
  PLAN --> SM
  SM --> DB
```

### Components

| Component | Responsibility | Key details |
|---|---|---|
| **Game Scanner** | Enumerate installs → `GameRecord{store, id, name, installDir, exeCandidates, engine, antiCheat}` | See §3 |
| **Library Watcher** | Keep the index fresh | `FileSystemWatcher` on `steamapps/`, Epic `Manifests/`, `C:\XboxGames`; 2 s debounce; hourly full reconcile (watchers drop events) |
| **AntiCheat / Engine detector** | Classify each install | Evidence = install files, services, drivers, running processes. Result is `none \| <kind> \| unknown`. Only `none` *plus* a profile allowing Tier 1/3 unlocks them |
| **Hardware / Display profiler** | Active resolution + **max refresh at that resolution** | `QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS)` → active mode (refresh is a rational, e.g. 143.981 Hz); enumerate `EnumDisplaySettingsEx` modes at the native resolution for max Hz. App manifest must be **PerMonitorV2 DPI-aware** or Windows virtualises the resolution. GPU vendor/VRAM/driver via DXGI; CPU/RAM via WMI; flags: HAGS, resizable BAR, HDR |
| **Profile Engine** | Map settings ⇄ files | Schema-validated JSON profiles; adapters (`ue-gameusersettings`, `generic-ini/json/xml`, `kv-cfg`); **BackupManager** (snapshot + hash before first write, one-click revert, verify-after-write, detect game re-serialising on exit) |
| **PresentMon Collector** | Run PresentMon, return `FrameRow[]` | §1. Never touches the game process |
| **Solver** | `(profile, hw, mode, history) → next config or final` | §5. Pure functions |
| **Safety Gate** | Decide which tier may run | §4 |
| **Session state machine** | `Idle → Backup → Warmup → Measure → Analyse → (Apply → Measure)* → Validate → Commit/Revert` | Persisted so a crash mid-run restores the backup on next launch |
| **UI** | Library, wizard, live run view, before/after diff, revert | Never calls Win32 or the solver directly |

### Solution layout

```
GameBench.sln
  src/GameBench.Core        domain types: GameProfile, Config, FrameRow, RunSummary   (pure)
  src/GameBench.Solver      summarizer, classifier, model, planner                    (pure)
  src/GameBench.Discovery   store providers, watcher, anti-cheat detector
  src/GameBench.System      display + hardware (CsWin32)
  src/GameBench.Profiles    schema, adapters, backup/restore
  src/GameBench.Telemetry   PresentMon runner, CSV mapper, PDH extras
  src/GameBench.Engine      tier executors, SafetyGate, launcher, session state machine
  src/GameBench.Vision      Tier 3 plugin — separate assembly, optional download
  src/GameBench.App         WPF
  tests/GameBench.FakeGame  synthetic D3D11 app with a known, tunable cost model + settings file
  tools/PresentMon/         pinned binary + LICENSE
```

---

## 3. Game discovery

| Source | Where | Notes |
|---|---|---|
| **Steam** | `HKCU\Software\Valve\Steam\SteamPath` (fallback `HKLM\…\WOW6432Node\Valve\Steam\InstallPath`) → `steamapps/libraryfolders.vdf` → each library's `appmanifest_*.acf` | `appid`, `name`, `installdir`, `StateFlags == 4` (fully installed). ACF has **no exe path** → exe via profile `match`, then heuristics |
| **Epic** | `C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests\*.item` (JSON) | `DisplayName`, `InstallLocation`, `LaunchExecutable`, `AppName`, `CatalogItemId`; skip `bIsIncompleteInstall` |
| **GOG** | `HKLM\SOFTWARE\WOW6432Node\GOG.com\Games\<id>` (`gameName`, `path`, `exe`) and `goggame-*.info` in install dirs | |
| **Xbox / Game Pass** | `C:\XboxGames\<Title>\Content\MicrosoftGame.config` (XML: identity, exe list, display name); `Windows.Management.Deployment.PackageManager` for the current user | `WindowsApps` is ACL-locked; use `XboxGames`. Config dir token is **`WinGDK`** for these builds |
| **Heuristic** | `Program Files*\*`, `Games\`, user-added folders | Engine fingerprints: Unreal = `*-Win64-Shipping.exe` + `Engine\Binaries\ThirdParty`; Unity = `UnityPlayer.dll` + `*_Data\` |

Later providers: EA App, Ubisoft Connect, Battle.net — same `IGameProvider` interface.

**Unreal config path:** `%LOCALAPPDATA%\<ProjectName>\Saved\Config\<ConfigPlatform>\GameUserSettings.ini` where `ConfigPlatform` is `Windows` (UE5), `WindowsNoEditor` (UE4), `WinGDK` (Xbox/MS Store). Scalability keys (`sg.*Quality`) live in `[ScalabilityGroups]`; `bUseVSync` / `FrameRateLimit` in `[/Script/Engine.GameUserSettings]`; cvar overrides in `Engine.ini [SystemSettings]`.

---

## 4. Autonomy tiers and the anti-cheat safety architecture

### Tier selection (computed by `SafetyGate`, never by the UI)

```
if antiCheat.kind != none           → max tier = 2        (includes kind == unknown)
else if profile.verifiedOn matches  → tier 1 if benchmark.kind in {cli, scripted-map}
else if profile.vision.singlePlayerVerified → tier 3
else                                → tier 2
```

The schema itself enforces this (`allOf` rules): an anti-cheat profile listing tier 1 or 3 **fails validation**, as does an anti-cheat profile that writes to the install dir, tier 3 without a `vision` block, and tier 1 with a manual-play benchmark. (Tested by `schemas/test_schema.py`.)

**Detection evidence** (any hit ⇒ anti-cheat present):

| Kind | Evidence |
|---|---|
| EAC | `EasyAntiCheat\` dir, `EasyAntiCheat_EOS_Setup.exe`, service `EasyAntiCheat*` |
| BattlEye | `BattlEye\` dir, `BEService.exe`, `BEClient_x64.dll`, service `BEService` |
| Vanguard | system-wide: `C:\Program Files\Riot Vanguard`, service `vgc`, driver `vgk` |
| Ricochet | known-title list + install files (profile-supplied signatures) |
| Others | XIGNCODE3, GameGuard, Denuvo AC — signature lists in the profile, shipped as data |

**Runtime guard:** immediately before any Tier 1/3 action, re-scan for anti-cheat processes/services; if one appears (game update added EAC), abort and downgrade to Tier 2.

### Tier 1 — Autonomous config + built-in benchmark
Back up → write config (game closed) → launch via CLI benchmark / scripted map → PresentMon for `durationSec` → solver → repeat. One discarded **warm-up run** first (shader/PSO caches), not counted in the cap.

### Tier 2 — Assisted safe mode (competitive / anti-cheat titles)
Hard rules for this executor (enforced by *not having the capability*, not by policy text):

- ❌ No DLL injection, no overlays hooked into the game, no `SendInput`, no screen capture of the game window.
- ❌ **No `OpenProcess` on the game PID** — anti-cheat drivers strip/flag handles. Observe the process by polling a `CreateToolhelp32Snapshot` (name/PID only).
- ❌ No writes to the install directory; user-data config only.
- ✅ Edit config **out of game**; launch via the store URI (`steam://rungameid/…`, `com.epicgames.launcher://…`), not as our child process.
- ✅ PresentMon (ETW, out-of-process) for a 30 s window. Start on a **global hotkey** (`RegisterHotKey`) or toast + sound countdown; if the user never presses it, auto-select the worst sustained 30 s window of the session. Reject captures with < 25 s or < ~1500 frames.
- ✅ Cap 3 iterations (each costs a game restart and a manual 30 s). Use the model more aggressively (bigger jumps), and a larger noise margin because scenes are not repeatable.
- ✅ **Cloud-synced settings** (`settingsSyncedFromCloud`): Valorant, CS2 (Steam Cloud) etc. may overwrite local edits; the adapter warns and verifies after launch.

> ETW consumption is out-of-process and non-injecting, which is the whole reason for choosing PresentMon. I would still lab-test each anti-cheat (EAC, BattlEye, Vanguard, Ricochet) with Tier 2 before shipping a title, keep a remotely-updatable per-title kill switch, and show a plain-language risk notice. I can't verify any publisher's stance from here.

### Tier 3 — Vision agent (single-player fallback, optional plugin)

```csharp
public interface IMenuNavigator
{
    Task<NavResult> ApplyAsync(NavGoal goal, IScreenSource screen, IInputSink input,
                               AuthorizedPlan plan, CancellationToken ct);
}
public interface IVlmClient   // swappable: cloud API or local VLM (e.g. via Ollama / ONNX)
{
    Task<VlmAction> NextActionAsync(Screenshot shot, GoalContext ctx, IReadOnlyList<Step> history, CancellationToken ct);
}
```

- **Gate:** `profile.vision.singlePlayerVerified == true` **and** `antiCheat.kind == none` **and** per-game explicit user consent. Offline modes of anti-cheat games are *not* an exception — anti-cheat present ⇒ Tier 2.
- **Constrained action space:** `click | key | scroll | wait` only, no free-text typing, `maxSteps` cap, global kill hotkey, capture only the game window (`Windows.Graphics.Capture`).
- **Verify, don't trust:** after each change, a second screenshot is read back and compared with the intended value.
- **Compile once:** a successful navigation is recorded as a replayable macro, so the VLM is a one-time cost per game/build, not per run.
- **Privacy:** screenshots may leave the machine if a cloud VLM is used — opt-in, with a local-model option.

---

## 5. Optimisation algorithm

Implemented and run in [`prototype/solver_sim.py`](prototype/solver_sim.py); the pseudocode below is that file condensed. Thresholds live in a config file, not in code.

### 5.1 Targets and measurement protocol

```
Visuals:      avg ≥ 60   and  p1 ≥ 55                      (measured UNCAPPED, then validated with a 60 FPS cap)
Performance:  avg ≥ 0.90·Hz  and  p1 ≥ 0.75·Hz             (both configurable)

"pass" must clear the target by NOISE (3%) — a p99 is a noisy statistic (see §5.4)
```

- **p1** = `1000 / percentile(FrameTime, 99)`. (The alternative "mean FPS of worst 1% of frames" is shown too, but one definition must drive decisions.)
- Drop the first ~5 s; drop **generated frames** (`FrameType` ≠ application) so frame generation can't fake a 60 FPS result. Frame generation is off by default (`allowFrameGeneration=false`) because it adds latency and breaks the meaning of "1% low".
- Visuals measures uncapped because a cap makes every config look like 60 avg. Visuals reserves the **last of the 5 runs** for the capped validation; Performance does not need one.
- On a fixed-refresh monitor whose Hz is not a multiple of 60 and no VRR, 60 FPS cannot be paced evenly — surface this to the user (suggest a 60/120 Hz mode) instead of silently reporting success.

### 5.2 Summaries and classification

```python
def summarize(rows):
    f   = [r for r in rows if r.FrameType in (APPLICATION, NOTSET) and r.t >= WARMUP_S]
    ft, gpu, cpu = [r.FrameTime...], [r.GPUBusy...], [r.CPUBusy...]
    s.avg_fps   = 1000 / mean(ft)
    s.p1_fps    = 1000 / percentile(ft, 99)
    s.gpu_ratio = mean(gpu) / mean(ft)            # fraction of the frame the GPU was busy
    s.cpu_ratio = mean(cpu) / mean(ft)
    s.hitchy    = percentile(ft, 99) > 2.0 * median(ft)
    s.capped    = cv(ft) < 0.04 and s.gpu_ratio < 0.85
                  and any(|mean(ft) - 1000/L| / mean(ft) < 2% for L in {30,60,72,90,120,144,165,240,Hz,Hz-3})
                  or sync_interval > 0 for ≥90% of frames
    # headroom: CPUBusy is NOT trusted when capped (a limiter's Sleep looks like CPU work)
    work        = [max(g, 0 if s.capped else c) for g, c in zip(gpu, cpu)]
    s.pot_avg   = 1000 / mean(work)               # potential FPS if uncapped
    s.pot_p1    = 1000 / percentile(work, 99)

def classify(s):
    if s.capped:                                              return CAPPED       # use pot_* for headroom
    if s.hitchy and s.gpu_ratio < .8 and s.cpu_ratio < .8:    return STUTTER      # lows bad while both engines idle → VRAM/streaming/shader
    if s.gpu_ratio >= .90 and s.gpu_ratio >= s.cpu_ratio-.02: return GPU_BOUND
    if s.cpu_ratio >= .85 and s.gpu_ratio < .80:              return CPU_BOUND
    if s.gpu_ratio >= .80 and s.cpu_ratio >= .80:             return BALANCED
    return UNDETERMINED
```

Thresholds are starting points; they are calibrated in M1 against `FakeGame` and real captures.

### 5.3 Model, planner and loop

```python
# --- cost model --------------------------------------------------------------
# profile.impact.gpu[i] = fraction of max-settings GPU frame time recovered when setting i goes top→bottom
shape(cfg, res) = 1 - Σ_i  impact[i][res] * (1 - costFactor_i(level_i)) / (1 - costFactor_i(bottom))

class Model:                       # every measured run is an anchor taken from GPUBusy / CPUBusy
    anchors_gpu = [(shape_gpu(cfg), mean(GPUBusy))...]
    anchors_cpu = [(shape_cpu(cfg), mean(CPUBusy))...]      # skip capped runs
    predict_ms(cfg) = max( scale_from_nearest(anchors_gpu, shape_gpu(cfg)),
                           scale_from_nearest(anchors_cpu, shape_cpu(cfg)) ) * 1.02
    tail            = p99(ft) / mean(ft)                    # last measured
    fits(cfg, T, safety) = 1000/predict_ms(cfg)            >= T.avg * (1 + safety/2)
                       and 1000/(predict_ms(cfg)*tail)     >= T.p1  * (1 + safety)

# --- planner: re-plan from the bottom with the calibrated model ---------------
def plan(model, T, safety, mode):
    cfg = lowest_quality_with_pins(mode)
    loop:
        best = argmax over settings i (raiseEligible in this mode, not pinned, not at top)
               of  visual_gain(i) / (Δpredicted_p99_ms(i) + 0.05)     # +0.05 ms: free upgrades first
               subject to model.fits(cfg with i raised one level, T, safety)
        if none: return cfg
        cfg = cfg with best raised
```

Why the bottleneck is respected without a hand-written decision tree: `predict_ms` takes `max(gpu, cpu)`. Raising a GPU-only setting while CPU-bound costs **0 ms** ⇒ it is bought first ("free fidelity"). Raising a cost that sits on the limiting resource costs real ms ⇒ bought last. Lowering a CPU setting when GPU-bound buys nothing ⇒ never chosen.

```python
def optimize(game, hw, mode, tier):
    T       = targets(mode, hw.hz)
    budget  = (MAX_RUNS_TIER2=3 if tier==2 else MAX_RUNS=5) - (1 if mode==VISUALS else 0)
    model   = Model(priors=hw.gpu_class_prior)            # bundled GPU-class table; fallback VRAM+vendor
    safety  = 0.04
    lo, hi  = -1, len(presets)                            # highest preset known to pass / lowest known to fail
    best = closest = None;  tried = {}

    cfg = highest preset the *prior* says fits                          # run 1
    for run in 1..budget:
        s    = summarize(measure(cfg, tier))
        diag = classify(s);   ok = passes(s, T)           # passes() uses pot_* when capped, and requires +NOISE
        model.calibrate(cfg, s);   tried += cfg
        if ok and fidelity(cfg) > fidelity(best): best = cfg
        closest = max_by(eff_p1)                          # fallback if nothing ever passes
        if not ok: safety += 0.03                         # model was optimistic → widen margin
        if run == budget: break

        # Phase A (≤ 2 runs): coarse preset bracket search, model-guided instead of blind bisection
        if run <= COARSE_RUNS and cfg is a preset and lo+1 < hi:
            lo/hi updated from ok;   nxt = highest preset in (lo,hi) the model says fits   (else lo+1)
        # Phase B: fine re-plan on the calibrated model
        if nxt is None or nxt in tried:
            nxt = plan(model, T, safety, mode)
            if nxt in tried or fidelity(nxt) <= fidelity(best) + 0.005: break      # nothing better to try
        cfg = nxt

    if best is None:  return Result(closest, verified=False, reason="hardware-limited")   # honest best effort
    if mode == VISUALS:                                    # reserved run: apply 60 FPS cap, re-measure
        if p1(measure(best + cap60)) < T.p1:  best = max_by_p1(all measured passes);  # fall back, flag not re-validated
    return Result(best, verified=True)
```

**Diagnosis → action table** (what the planner ends up doing; `diag` is also shown to the user):

| Diagnosis | Meaning | What changes | What is deliberately *not* touched |
|---|---|---|---|
| `GPU_BOUND` | `GPUBusy ≈ FrameTime` | resolution scale / upscaler, shadows, RT, GI, volumetrics, reflections (cheapest-fidelity first: `adjustTier` 1 → 2 → 3) | CPU-only settings (view distance, crowd) — they buy nothing |
| `CPU_BOUND` | `CPUBusy ≈ FrameTime`, GPU idle | view distance, crowd/object density, shadow distance, physics; and **raise** GPU-only settings for free | resolution, upscaler (do not help) |
| `CAPPED` | stable frame time at a cap, GPU not saturated | use `pot_*` for headroom; remove cap if possible | — |
| `STUTTER` | bad 1% low, both engines idle | VRAM/streaming-pool/textures, then rerun to rule out shader compile | nothing else until a warm rerun |
| `BALANCED` / `UNDETERMINED` | both busy / unclear | model decides from predicted bottleneck | |

*(`STUTTER`'s VRAM branch is described but not exercised by the simulation.)*

### 5.4 What the simulation showed (and what it changed)

200 games (5 hardware scenarios × 2 modes × 20 random "true" cost models, each profile mis-authored by ±30% log-normal noise per weight), compared against an exhaustive-search oracle (131k configs):

- **144 of 145 feasible cases solved within the cap** (a measured-passing config; feasible = the oracle finds any config that clears the target + noise margin). The other 55 of 200 were *infeasible hardware* (e.g. 7 of 20 weak-GPU Visuals seeds can't reach 55 p1 even at the lowest settings) and are reported as hardware-limited with a best-effort config, never as success.
- **Fidelity vs. oracle (mean):** 0.93–1.00 in Visuals; 0.79–0.95 in Performance (the oracle ignores per-mode `raiseEligible`, so ~0.9 is effectively the ceiling there; the 0.79 case is the one with a prior 2× off and only 2 feasible seeds).
- Three design changes the simulation forced, now reflected above:
  1. **Raise-only local search left fidelity on the table** — as low as 0.53 of the oracle's (it can't trade a costly low-value setting for a cheap high-value one). → re-plan from the bottom with the calibrated model.
  2. **One global model base (calibrated on the last run) mispredicted badly after a failing run** and "proved" the lowest settings couldn't fit. → nearest-anchor model.
  3. **p99 is a noisy statistic** — a config passing by 1% failed the validation run on resampling. → require a 3% noise margin (to be *measured*, not assumed, in M1: run the same config 10× and use the observed p1 spread) and a measured-pass fallback.

The sim is a synthetic game with independent per-setting costs and Gaussian noise — it validates the *logic*, not real-world accuracy. Real games have interacting settings, scene-dependent cost and shader-compile hitches. Expect to retune thresholds against real captures.

---

## 6. Data schema

Full JSON Schema: [`schemas/game-profile.v1.schema.json`](../../schemas/game-profile.v1.schema.json). Example: [`profiles/ue-generic.json`](../../profiles/ue-generic.json).

Shape, abridged:

```jsonc
{
  "schemaVersion": 1,
  "id": "ue-generic",
  "extends": "…",                       // optional parent profile
  "match": { "steamAppId": 0, "epicAppName": "", "exeGlobs": ["*-Win64-Shipping.exe"] },
  "antiCheat": { "kind": "none|eac|battleye|vanguard|ricochet|…|unknown",
                 "signatures": { "installFiles": [], "services": [], "drivers": [], "processes": [] },
                 "settingsSyncedFromCloud": false },
  "allowedTiers": [1, 2],               // schema forbids 1/3 when antiCheat.kind != none
  "vision": { "singlePlayerVerified": true, "menuPathHint": "…", "maxSteps": 60 },     // required iff tier 3
  "config": { "adapter": "ue-gameusersettings",
              "files": [{ "id": "gus", "pathTemplate": "%LOCALAPPDATA%\\{ProjectName}\\Saved\\Config\\{ConfigPlatform}\\GameUserSettings.ini",
                          "format": "ini", "writeLocation": "user-data", "rewritesOnExit": true }] },
  "settings": [{
      "id": "shadow_quality", "file": "gus",
      "locator": { "section": "ScalabilityGroups", "key": "sg.ShadowQuality" },
      "type": "int", "domain": "gpu+cpu", "adjustTier": 1,
      "levels": [{ "value": 0, "costFactor": 0.15, "visualFactor": 0.30 }, "…"],
      "impact": { "gpu": 0.09, "cpu": 0.04, "vramMb": 300, "visual": 0.45 },     // the performance-impact weights
      "modes": { "performance": { "raiseEligible": false, "visualWeightScale": 0.4 } }
  }],
  "presets": [{ "id": "high", "values": { "shadow_quality": 2, "…": 0 } }],
  "frameCap": { "uncap": { "vsync": "False", "fps_limit": 0 }, "apply": { "fps_limit": "{fps}" } },
  "benchmark": { "kind": "cli|scripted-map|builtin-ui|manual-play|none",
                 "launch": { "via": "exe|steam-uri|epic-uri|xbox-aumid|gog-exe", "args": ["-benchmark", "-seconds={seconds}"] },
                 "processNames": ["Game-Win64-Shipping.exe"],       // what PresentMon filters on (NOT the launcher)
                 "warmupSec": 5, "durationSec": 60, "captureSecTier2": 30,
                 "completion": { "type": "process-exit", "timeoutSec": 120 } }
}
```

Semantics worth knowing:

- **`impact.gpu` / `impact.cpu`** = fraction of max-settings frame time recovered when the setting goes top → bottom (sum over settings ≤ 1). `costFactor` per level interpolates inside that. This is what makes weights *authorable* by a human with a profiler, and it is the only prior the solver needs.
- **`impact.visual` + `levels[].visualFactor`** = perceptual cost; `modes.*.visualWeightScale` lets Performance mode care less about fidelity; `raiseEligible:false` keeps shadows/GI/volumetrics low in competitive mode, `true` lets textures/view distance rise for clarity.
- **`modes.*.pin`** forces a value (e.g. V-Sync off while measuring).
- **`verifiedOn`** (game build + GPU vendors + date): unverified profiles are Tier 2 only.

---

## 7. Phased MVP roadmap

Each milestone ends with something demonstrable. Durations assume 1–2 engineers and are estimates.

### M1 — Single-game Unreal prototype, closed loop *(~5 weeks)*
**Goal:** one packaged UE5 test project, Visuals mode, converges in ≤ 5 runs with no human.

- **Week 1 spike (de-risk first):** pin PresentMon, freeze CSV mapper on NVIDIA + AMD + Intel; confirm `GPUBusy` exists and is sane on each; confirm ETW access via "Performance Log Users".
- `GameBench.Core/Solver/Telemetry/Profiles/System` + CLI harness (WPF comes later): display profiler, PresentMon runner, summarizer/classifier, `ue-gameusersettings` adapter with backup/restore, port of `solver_sim.py` to C# with the same fixtures.
- Test game: packaged UE5 **Development** build with a deterministic camera fly-through map and `-benchmark -seconds=N` / `-ExecCmds` (verify the exact flags on the chosen UE version — shipping builds usually disable console commands, so don't assume a retail UE game supports this).
- `tests/GameBench.FakeGame`: synthetic D3D11 app with a known cost model, so the closed loop runs in CI/on any box.
- **Measure, don't assume:** run-to-run p1 spread (sets `NOISE`), shader-warmup effect, threshold calibration for `classify`.

**Exit criteria:** on ≥ 3 hardware setups (or one machine with GPU power-limit / resolution used to emulate weaker tiers) the loop returns a measured-passing config in ≤ 5 runs; re-running the result reproduces p1 within the measured noise; revert restores the byte-identical original config; `FakeGame` end-to-end test green in CI.

### M2 — Multi-game product: discovery, UI, Performance mode, Tier 2 *(~6 weeks)*
- Scanner (Steam/Epic/GOG/Xbox + heuristics), AntiCheat/Engine detector, SQLite history.
- WPF app: library, wizard (mode + game), live run view, before/after diff, one-click revert; installer (adds user to Performance Log Users; code-signed).
- Performance mode (`avg ≥ 0.9·Hz`), `raiseEligible` rules, frame-cap handling, `GPUBusy`-based headroom for capped runs.
- `SafetyGate` + schema rules + runtime AC re-scan; **Tier 2 executor** (hotkey capture, toolhelp-only process observation, 3-iteration cap).
- **8–10 curated profiles**: ≥ 2 with a CLI/built-in benchmark (Tier 1), ≥ 2 anti-cheat titles (Tier 2 lab-tested), generic UE.
- Profile authoring tool: capture a settings-sweep, fit `impact` weights from measured deltas rather than guessing.

**Exit criteria:** a fresh Windows 11 box: install → library populated → one-click optimise on a Tier 1 game and a Tier 2 game; no handle opened to any anti-cheat process (verified with Process Monitor / handle tracing); app idle < ~80 MB.

### M3 — Always-on and extensible *(~6–8 weeks)*
- Library watcher (background, tray), reconcile, change detection on game updates (profile `versionKey` mismatch ⇒ force re-verify, never blind-write).
- Signed, remotely-updatable **profile pack** + per-title kill switch; auto-update (e.g. Velopack).
- **Tier 3 plugin** (`GameBench.Vision`): window capture, constrained input, VLM client interface with cloud + local implementations, verify-after-set, macro compilation, strict single-player gating and consent UI.
- PresentMon service/API for live view and GPU clock/power/temperature → **throttle detection** (invalidate runs where clocks dropped).
- Telemetry (opt-in) to improve the GPU-class prior; community-submitted results as a seed for iteration 0.

**Exit criteria:** profile update ships without an app release; Tier 3 succeeds on ≥ 3 offline single-player games and refuses on every anti-cheat title in the test list.

---

## 8. Risks

| Risk | Mitigation |
|---|---|
| **Profile coverage** — each game stores settings differently; many (Steam Cloud, binary, server-synced) can't be edited safely | Start with engine-generic adapters; `verifiedOn` metadata; Tier 2/3 fallbacks; tooling to author profiles from sweeps |
| Retail UE games usually have no benchmark/console | Be explicit: Tier 1 needs a CLI/scripted benchmark; otherwise it's Tier 2 (manual play) |
| Anti-cheat policy/behaviour changes | Allow-list tiering, no handles/injection in Tier 2, lab-test per title, remote kill switch |
| Game rewrites/reset its config | `rewritesOnExit`, write only while closed, hash-verify, `versionKey`, always keep backup |
| Noisy `p99` (scene drift, shader compile) | Warm-up run, noise margin measured per game, fixed-scene benchmark when available, larger margins + fewer iterations in Tier 2 |
| Thermal throttling / background load contaminating a run | PresentMon service telemetry (M3); until then, flag runs where `GPUBusy` ratio drops between identical configs |
| `GPUBusy` unavailable on some drivers | PDH GPU-engine fallback; classifier degrades to `UNDETERMINED` rather than guessing |
| Frame generation / driver-level FG hiding true frame rate | Filter generated frames; FG off by default |
| PresentMon CSV schema changes between versions | Pinned binary, header-sniffing mapper, startup self-test |
| 60 FPS on non-multiple Hz fixed-refresh display judders | Detect and tell the user; don't claim a "locked 60" you can't pace |

## 9. What was verified vs. assumed

**Verified here:** the profile schema validates the example profile; negative tests confirm that anti-cheat/unknown-AC + tier 1, anti-cheat + install-dir write, tier 3 without `vision`, and tier 1 + manual-play are all rejected, while anti-cheat + tier 2 is accepted. The solver logic runs and converges as reported in §5.4 (`python docs/history/prototype/solver_sim.py`, `python docs/history/prototype/oracle_eval.py`); schema tests: `python schemas/test_schema.py`.

**Assumed, to be checked in M1 week 1:** exact PresentMon 2.x CLI flags and CSV column names; that `GPUBusy` is populated on all three GPU vendors; UE benchmark CLI flags (`-benchmark`, `-seconds`, `-ExecCmds`) on the chosen engine version; anti-cheat behaviour with an ETW consumer running (lab test per title).
