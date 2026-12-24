<img src="assets/icon.svg" width="64" height="64" alt="">

# GameBench

**Record a play session with one hotkey. See exactly what limited your frame rate. Change a setting, record again, compare.**

GameBench reads your game's frame timing from Windows (Intel **PresentMon**, via ETW) and turns it into something you can act on:

- **FPS over time** and **frame time over time** — average, 1% low, and the worst frame in every few seconds.
- **CPU vs GPU** — which one was the bottleneck, when, and for how much of the session (a colour-coded "limited by" strip).
- **Stutter** — how many hitches, how often and how much time they cost; the worst ones with what was measured during them (not a claimed cause); a frame-time histogram and a percentile curve of the stutter tail.
- **Automatic exclusions** — on an untrimmed recording, startup, loading stalls and focus loss are left out, and listed. The 1% low is 1000 / the 99th-percentile frame time.
- **Every frame** — a zoomable view of the raw frames in any 2–60 s window.
- **Plain-language findings** — the limiter (GPU, CPU, frame cap, or mixed) with a confidence level and the numbers behind it, judged from how busy the GPU was; V-Sync / compositor warnings; and a verdict against your goal.
- **Compare two recordings side by side** — overlaid charts, per-metric deltas (green/red), and the game settings and PC changes between the two, where GameBench could read them.

It never launches your game or changes your game's files, and GameBench's own code never touches the game process. The bundled PresentMon's behaviour toward games has not been verified, so don't assume it is safe alongside anti-cheat without checking it yourself.

## Install

`dist\GameBench-Setup.exe` (per-user, no admin rights needed, Desktop + Start Menu shortcut, "Apps & features" entry) or unzip `dist\GameBench-portable.zip` and run `GameBench.exe`. Self-contained — no .NET needed. Windows will probably show SmartScreen ("unknown publisher") because the build is unsigned. Upgrading over an old version: close GameBench first (including from Task Manager).

Rebuild: `powershell -ExecutionPolicy Bypass -File build\package.ps1` (needs the .NET 10 SDK).

## Using it

1. **Open GameBench.** It asks for Windows administrator approval **once, at startup** (so frame timing can be read). Approve it, then minimise the window. ("Enable one-click recording" in Settings removes the prompt entirely, after a sign-out/in.)
2. **Start your game however you like** — Steam, EA app, Epic, a shortcut. GameBench doesn't launch or track it. Games with strict anti-cheat, such as Battlefield 6, need GameBench running and the recorder armed **before the game starts**: some anti-cheat systems stop Windows from creating the trace session once the game is running.
3. In the scene you want to measure, press the hotkey (default **Ctrl+Shift+F9**). You hear a sound; recording runs **for as long as you like** (default safety stop: 2 hours). Press the hotkey again to stop (second sound), then a third when it's saved.
4. **Recordings** opens with the analysis. Everything that presents frames is captured; the game is picked automatically (a known game from your library wins; otherwise the busiest app) — change it from the *Game process* dropdown if it's wrong.
5. **Trim the range** with the sliders (skip loading screens / menus), choose a **Goal** (Visuals 60 FPS · Balanced 90 FPS · Performance = your monitor's Hz), and write what you had set in the **Notes** box.
6. Change a setting in the game → record again → pick the first recording in **Compare with**.

GameBench reads the game's settings file (never writing to it) when recording starts, when it stops and again after the game closes, and saves the graphics values with the recording. Compare then shows what changed, before and after; values it can't name are shown as written in the game's file. Some games only save settings when they close, so "no saved change" doesn't prove nothing changed. If a game's settings aren't found, use **Find my settings** (in the report or in Settings).

To know where games keep their settings, GameBench can download a public list (the [Ludusavi Manifest](https://github.com/mtkennerly/ludusavi-manifest), MIT, compiled from [PCGamingWiki](https://www.pcgamingwiki.com), CC BY-NC-SA 3.0) from GitHub about once a week. Nothing about you or your games is sent. Turn it off in Settings and the downloaded copy is deleted.

## What has and hasn't been verified

Verified here (`dotnet test` — the xUnit suite; `build\test-installer.ps1` — 10 checks; UI rendered off-screen from synthetic recordings and inspected):

- the analyser (timelines, bottleneck share over time, hitch detection and cause, histogram, percentiles, range selection, loading-screen gaps, hour-long recordings), PresentMon CSV parsing (fast streaming reader; truncated/half-written lines; live tail of a file that is still being written),
- the recorder state machine (arm → one hotkey starts → one hotkey stops → saves; failure paths; process picking), the recording store, the elevated-helper pipe protocol and its input validation, anti-cheat/engine detection, read-only config reading,
- the global hotkey registers on this machine, and the installer installs, runs with no .NET present, and uninstalls.

Game discovery is only partly tested: the automated tests cover Steam's VDF parsing and the EA provider. On one PC with Steam, Epic, EA app and plain-folder installs, a manual check matched all 10 games found. The GOG and Xbox scanners have not been checked against real installs.

**Real games:** session logs from 2026-11-21 show successful real recordings of Battlefield 6 and PlanetSide 2. Other games have not been recorded here. Most automated tests use synthetic recordings and a stand-in for PresentMon. The first things to run on a new machine are **Settings → Test recording (6 s)** (records every app for 6 s and lists what it saw, no game needed), then a real session. Everything GameBench does is written to `%LOCALAPPDATA%\GameBench\logs\session.log` — including the exact PresentMon command line and PresentMon's own output — so any failure can be diagnosed from that file (Settings → *Log file*).

## Why it works this way

Earlier versions launched games, drove PresentMon per game and tried to auto-tune settings. Process-tracking a launching game is fragile (EA's launcher, for example, starts and restarts the game's exe while it boots, and the app concluded the game had closed), and automated tuning needs per-game knowledge that isn't there. Recording *everything* from one hotkey and analysing afterwards removes the fragile part, and puts the decisions in your hands with better information.

## Safety

GameBench only (a) reads Windows' ETW frame-timing events through the bundled PresentMon, (b) registers one global hotkey with `RegisterHotKey`, and (c) *reads* config files in your user profile. GameBench's own code never launches, hooks, injects into, draws over, captures, or opens a handle to a game, and never writes to a game's files (the config writer from earlier versions was removed). The bundled Intel PresentMon is a separate program; what it does with the game process has not been verified here. The elevated helper runs only the bundled PresentMon with validated arguments, over a pipe restricted to your account.

## Layout

```
src/GameBench.Core       frames → analysis (timeline, bottlenecks, hitches, insights), solver/model used for suggestions. Pure, no I/O.
src/GameBench.Platform   PresentMon CSV reader + live tail, recorder, recording store, discovery, config reader, elevated helper
src/GameBench.App        WPF UI: Record, Recordings (analysis + compare), Games, Settings; ScottPlot charts
                         (also: --selfcheck [file], --screenshot out.png [--page P] [--compare] [--scroll N] with throwaway demo data)
tests/GameBench.Tests    xUnit (uses a throwaway data folder, never your real one)
profiles/                game settings profiles (JSON; schemas/game-profile.v1.schema.json)
tools/PresentMon/        pinned PresentMon 2.6.0 console build (MIT, Intel; licence in LICENSE.txt)
build/                   package.ps1 (publish + zip + installer), installer scripts, installer test
docs/history/            shelved design notes (ARCHITECTURE.md) and prototype scripts — kept for reference, not the shipped app
```

## Troubleshooting

- `GameBench.exe --selfcheck report.txt` writes hardware, display, every game found (and how it will be recognised), whether the hotkey registers, and what's recorded.
- Data lives in `%LOCALAPPDATA%\GameBench`: `recordings\<id>\capture.csv` (raw PresentMon data — open it in a spreadsheet if you like) + `recording.json` + `settings.json` (the game's graphics settings), `logs\`, `settings.json`.
- **"PresentMon … exit code 6 / access denied"** → Windows refused to let PresentMon start its trace. GameBench writes a diagnostic report to the log automatically the first time this happens (token privileges, existing trace sessions, anti-cheat services, and four PresentMon variants); **Settings → Diagnose recording problems** produces it on demand, and `GameBench.exe --diagnose-capture report.txt` produces it from an administrator terminal (or, after a sign-out/in, from a normal one if you're in the "Performance Log Users" group). Send that report along with `session.log`.
- "Hotkey is already used" → pick another in Settings. "Recorder not armed" → click *Arm recorder* on the Record page (the admin prompt was declined or not yet shown).
- A 2-hour recording is ~250 MB on disk and needs a few seconds to open.
- Battlefield 6 writes most quality levels as numbers, so GameBench shows them as written in the game's file.

Created in [T3 Code](https://t3.codes).
