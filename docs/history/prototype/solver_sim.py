"""
Reference implementation of the GameBench optimisation loop, run against a
synthetic "game" whose true cost model differs from the profile's priors.

Purpose: prove the decision logic in docs/history/ARCHITECTURE.md converges within the
run cap *before* it is ported to C#. The functions below map 1:1 onto the
pseudocode (summarize / classify / passes / headroom / optimize).

Not modelled: VRAM pressure, shader-compile hitches beyond random spikes,
frame generation, run-to-run scene drift (Tier 2).

    python prototype/solver_sim.py
"""
import json, math, random, statistics as st
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROFILE = json.loads((ROOT / "profiles" / "ue-generic.json").read_text(encoding="utf-8"))
S = {s["id"]: s for s in PROFILE["settings"]}
IDS = list(S)

# ---------------------------------------------------------------- constants
MAX_RUNS        = 5
COARSE_RUNS     = 2
SAFETY0         = 0.04
NOISE           = 0.03      # run-to-run p1 noise floor; a "pass" must clear the target by this much (measure it in M1)
SAFETY_STEP     = 0.03      # extra margin after every measured failure
RAISE_HEADROOM  = 1.08
GPU_BOUND_RATIO = 0.90
CPU_BOUND_RATIO = 0.85
CAP_CV          = 0.04
WARMUP_S        = 5.0


# ------------------------------------------------------- config / cost model
def pin_of(sid, mode):
    return S[sid].get("modes", {}).get(mode, {}).get("pin")

def level_idx(sid, value):
    return next(i for i, l in enumerate(S[sid]["levels"]) if l["value"] == value)

def searchable(mode):
    return [i for i in IDS if pin_of(i, mode) is None]

def fix_pins(cfg, mode):
    cfg = dict(cfg)
    for sid in IDS:
        p = pin_of(sid, mode)
        if p is not None:
            cfg[sid] = level_idx(sid, p)
    return cfg

def preset_cfg(preset, mode):
    cfg = {sid: level_idx(sid, v) for sid, v in preset["values"].items()}
    for sid in IDS:
        cfg.setdefault(sid, 0)
    return fix_pins(cfg, mode)

def shape(cfg, res):
    """Fraction of top-settings frame time still paid by `cfg` for resource `res` (gpu|cpu)."""
    saved = 0.0
    for sid in IDS:
        w = S[sid]["impact"][res]
        lv = S[sid]["levels"]
        if not w or lv[0]["costFactor"] >= 1:
            continue
        saved += w * (1 - lv[cfg[sid]]["costFactor"]) / (1 - lv[0]["costFactor"])
    return 1 - saved

def fidelity(cfg, mode):
    num = den = 0.0
    for sid in IDS:
        scale = S[sid].get("modes", {}).get(mode, {}).get("visualWeightScale", 1.0)
        w = S[sid]["impact"]["visual"] * scale
        num += w * S[sid]["levels"][cfg[sid]]["visualFactor"]
        den += w
    return num / den

def is_raisable(sid, mode):
    return S[sid].get("modes", {}).get(mode, {}).get("raiseEligible", True) and pin_of(sid, mode) is None

def vis_w(sid, mode):
    return S[sid]["impact"]["visual"] * S[sid].get("modes", {}).get(mode, {}).get("visualWeightScale", 1.0)


# ------------------------------------------------- synthetic ground-truth game
class FakeGame:
    """True per-setting weights are the profile's priors times lognormal(0, 0.3):
    the solver has to cope with a mis-authored profile."""
    def __init__(self, gpu_ms_top, cpu_ms_top, seed):
        self.rng = random.Random(seed)
        self.g0, self.c0 = gpu_ms_top, cpu_ms_top
        self.tg = {s: S[s]["impact"]["gpu"] * math.exp(self.rng.gauss(0, .3)) for s in IDS}
        self.tc = {s: S[s]["impact"]["cpu"] * math.exp(self.rng.gauss(0, .3)) for s in IDS}

    def _shape(self, cfg, w):
        saved = 0.0
        for sid in IDS:
            lv = S[sid]["levels"]
            if w[sid] and lv[0]["costFactor"] < 1:
                saved += w[sid] * (1 - lv[cfg[sid]]["costFactor"]) / (1 - lv[0]["costFactor"])
        return max(0.08, 1 - saved)

    def run(self, cfg, cap_fps=None, seconds=60.0):
        g = self.g0 * self._shape(cfg, self.tg)
        c = self.c0 * self._shape(cfg, self.tc)
        rows, t = [], 0.0
        cap_ms = 1000 / cap_fps if cap_fps else 0.0
        while t < seconds + WARMUP_S:
            gi = g * math.exp(self.rng.gauss(0, .05)) * (2.6 if self.rng.random() < .004 else 1)
            ci = c * math.exp(self.rng.gauss(0, .05)) * (2.2 if self.rng.random() < .003 else 1)
            ft = max(gi, ci) * 1.02
            if cap_ms and ft < cap_ms:
                ft = cap_ms
                ci = ft * .97          # limiter sleep pollutes CPUBusy (worst case)
            rows.append(dict(t=t, FrameTime=ft, GPUBusy=min(gi, ft), CPUBusy=min(ci, ft),
                             FrameType="Application", SyncInterval=0))
            t += ft / 1000
        return rows


# ------------------------------------------------------------- telemetry stats
def pct(xs, p):
    xs = sorted(xs)
    return xs[min(len(xs) - 1, math.ceil(p / 100 * len(xs)) - 1)]

def detect_cap(ft, gpu_ratio, hz):
    cv = st.pstdev(ft) / st.mean(ft)
    if cv >= CAP_CV or gpu_ratio >= .85:
        return False
    m = st.mean(ft)
    return any(abs(m - 1000 / L) / m < .02 for L in (30, 60, 72, 90, 120, 144, 165, 240, hz, hz - 3))

def summarize(rows, hz):
    f = [r for r in rows if r["FrameType"] in ("Application", "NotSet") and r["t"] >= WARMUP_S]
    ft = [r["FrameTime"] for r in f]
    gpu = [r["GPUBusy"] for r in f]
    cpu = [r["CPUBusy"] for r in f]
    s = dict(n=len(f), mean_ms=st.mean(ft), gpu_ms=st.mean(gpu), cpu_ms=st.mean(cpu))
    s["avg_fps"] = 1000 / s["mean_ms"]
    s["p99_ms"] = pct(ft, 99)
    s["p1_fps"] = 1000 / s["p99_ms"]
    s["gpu_ratio"] = s["gpu_ms"] / s["mean_ms"]
    s["cpu_ratio"] = s["cpu_ms"] / s["mean_ms"]
    s["hitchy"] = s["p99_ms"] > 2.0 * st.median(ft)
    s["capped"] = detect_cap(ft, s["gpu_ratio"], hz)
    work = [max(g, 0 if s["capped"] else c) for g, c in zip(gpu, cpu)]   # CPUBusy untrusted when capped
    s["pot_avg"] = 1000 / st.mean(work)
    s["pot_p1"] = 1000 / pct(work, 99)
    return s

def classify(s):
    if s["capped"]:                                                 return "CAPPED"
    if s["hitchy"] and s["gpu_ratio"] < .8 and s["cpu_ratio"] < .8: return "STUTTER"
    if s["gpu_ratio"] >= GPU_BOUND_RATIO and s["gpu_ratio"] >= s["cpu_ratio"] - .02: return "GPU_BOUND"
    if s["cpu_ratio"] >= CPU_BOUND_RATIO and s["gpu_ratio"] < .80:  return "CPU_BOUND"
    if s["gpu_ratio"] >= .8 and s["cpu_ratio"] >= .8:               return "BALANCED"
    return "UNDETERMINED"

def targets(mode, hz):
    return dict(avg_min=60.0, p1_min=55.0) if mode == "visuals" else dict(avg_min=.90 * hz, p1_min=.75 * hz)

def eff(s):
    return (s["pot_avg"], s["pot_p1"]) if s["capped"] else (s["avg_fps"], s["p1_fps"])

def passes(s, T):
    a, p = eff(s)
    return a >= T["avg_min"] * (1 + NOISE) and p >= T["p1_min"] * (1 + NOISE)

def headroom(s, T):
    a, p = eff(s)
    return min(a / T["avg_min"], p / T["p1_min"])


# --------------------------------------------------------------- predictive model
class Model:
    """Predicts GPU/CPU ms for any cfg. Every measured run becomes an anchor
    (shape, measured ms) taken straight from GPUBusy/CPUBusy; a prediction scales
    from the NEAREST anchor in shape space, so extrapolation distance stays short
    and a wrong profile prior is corrected after run 1. (CPUBusy from capped runs
    is not trusted: limiter sleep pollutes it.)"""
    def __init__(self, g0_prior, c0_prior):
        self.g_anchors = [(1.0, g0_prior)]                          # (shape, ms): priors until measured
        self.c_anchors = [(1.0, c0_prior)]
        self.tail, self.measured = 1.25, False

    def calibrate(self, cfg, s):
        if not self.measured:
            self.g_anchors, self.c_anchors, self.measured = [], [], True
        self.g_anchors.append((shape(cfg, "gpu"), s["gpu_ms"]))
        if not s["capped"]:
            self.c_anchors.append((shape(cfg, "cpu"), s["cpu_ms"]))
        self.tail = s["p99_ms"] / s["mean_ms"]

    @staticmethod
    def _at(anchors, sh):
        a_sh, a_ms = min(anchors, key=lambda a: abs(a[0] - sh))
        return a_ms * sh / a_sh

    def parts(self, cfg):
        g = self._at(self.g_anchors, shape(cfg, "gpu"))
        c = self._at(self.c_anchors, shape(cfg, "cpu")) if self.c_anchors else 0.0
        return g, c

    def predict(self, cfg):
        g, c = self.parts(cfg)
        m = max(g, c) * 1.02
        return m, m * self.tail

    def fits(self, cfg, T, safety):
        m, p99 = self.predict(cfg)
        return 1000 / m >= T["avg_min"] * (1 + safety / 2) and 1000 / p99 >= T["p1_min"] * (1 + safety)


# ------------------------------------------------------------ fine-tune planner
def plan(model, T, safety, mode):
    """Greedy knapsack on the *calibrated* model: start from the lowest quality
    and keep buying the visual gain with the best gain / predicted-p99-cost
    that still fits the target. Re-planning from the bottom (instead of nudging
    the last config) lets budget move between settings, and it only ever spends
    on what the model says is NOT the limiting resource for free."""
    cfg = fix_pins({s: 0 for s in IDS}, mode)
    while True:
        base_p = model.predict(cfg)[1]
        best, best_score = None, 0.0
        for sid in searchable(mode):
            l = cfg[sid]
            if l == len(S[sid]["levels"]) - 1 or not is_raisable(sid, mode):
                continue
            trial = dict(cfg); trial[sid] = l + 1
            if not model.fits(trial, T, safety):
                continue
            gain = vis_w(sid, mode) * (S[sid]["levels"][l + 1]["visualFactor"] - S[sid]["levels"][l]["visualFactor"])
            cost = max(model.predict(trial)[1] - base_p, 0.0)
            score = gain / (cost + 0.05)                            # +0.05ms: free upgrades first, no div-by-zero
            if score > best_score:
                best, best_score = trial, score
        if best is None:
            return cfg
        cfg = best


# ------------------------------------------------------------------ the loop
def key(cfg):
    return tuple(sorted(cfg.items()))

def optimize(game, hw, mode, log):
    T = targets(mode, hw["hz"])
    presets = PROFILE["presets"]
    budget = MAX_RUNS - (1 if mode == "visuals" else 0)           # visuals reserves the last run for the capped validation
    model = Model(hw["g0_prior"], hw["c0_prior"])
    safety, lo, hi = SAFETY0, -1, len(presets)                    # lo = highest preset known to pass, hi = lowest known to fail
    best, closest, tried, passed = None, None, set(), []                      # closest = highest-fps config seen (fallback if nothing passes)
    pcfgs = [preset_cfg(p, mode) for p in presets]

    # Phase A seed: highest preset the *prior* says will pass (else the lowest)
    cand = [i for i in range(len(presets)) if model.fits(pcfgs[i], T, safety)]
    cfg = pcfgs[max(cand) if cand else 0]

    for run in range(1, budget + 1):
        s = summarize(game.run(cfg), hw["hz"])
        diag, ok = classify(s), passes(s, T)
        model.calibrate(cfg, s)
        tried.add(key(cfg))
        log(f"  run {run}: fid={fidelity(cfg, mode):.2f} avg={s['avg_fps']:.0f} p1={s['p1_fps']:.0f} "
            f"gpu={s['gpu_ratio']:.2f} cpu={s['cpu_ratio']:.2f} {diag:<9} -> {'PASS' if ok else 'FAIL'}")
        if ok:
            passed.append((cfg, s))
            if best is None or fidelity(cfg, mode) > fidelity(best[0], mode):
                best = (cfg, s)
        if closest is None or eff(s)[1] > eff(closest[1])[1]:
            closest = (cfg, s)
        if not ok:
            safety += SAFETY_STEP                                  # model was optimistic: widen the margin
        if run == budget:
            break

        # ---- choose next config
        nxt = None
        if run <= COARSE_RUNS and cfg in pcfgs and lo + 1 < hi:    # Phase A: preset bracket search
            i = pcfgs.index(cfg)
            lo, hi = (i, hi) if ok else (lo, i)
            if lo + 1 < hi:
                cand = [j for j in range(lo + 1, hi) if model.fits(pcfgs[j], T, safety)]
                nxt = pcfgs[max(cand) if cand else lo + 1]
        if nxt is None or key(nxt) in tried:                       # Phase B: model-based re-plan
            nxt = plan(model, T, safety, mode)
            if key(nxt) in tried or (best and fidelity(nxt, mode) <= fidelity(best[0], mode) + .005):
                break                                              # nothing better to try
        cfg = nxt

    if best is None:                                               # never measured passing -> honest best effort
        return closest[0], closest[1], False
    verified = True
    if mode == "visuals":                                          # capped validation run (the reserved 5th run)
        s = summarize(game.run(best[0], cap_fps=60), hw["hz"])
        verified = s["p1_fps"] >= T["p1_min"]
        log(f"  validate@60cap: p1={s['p1_fps']:.0f} -> {'OK' if verified else 'FAIL'}")
        if not verified:                                           # fall back to the best-margin measured pass; no budget to re-validate
            fb = max(passed, key=lambda x: eff(x[1])[1])
            log(f"  fallback to measured config with p1={eff(fb[1])[1]:.0f} (uncapped, not re-validated)")
            return fb[0], fb[1], True
    return best[0], best[1], verified


# ------------------------------------------------------------------ scenarios
SCENARIOS = [
    # name,                      true gpu ms @top, true cpu ms @top, hz,  prior gpu, prior cpu
    ("strong GPU / 144 Hz",              9.0,  8.0, 144,  13.0,  6.0),
    ("mid GPU / 144 Hz",                22.0,  9.0, 144,  15.0, 11.0),
    ("weak GPU / 60-ish",               45.0,  7.0,  60,  30.0,  9.0),
    ("CPU-bound / 144 Hz",              10.0, 13.0, 144,   8.0, 10.0),
    ("mid GPU, prior 2x off / 165 Hz",  20.0, 10.0, 165,  40.0,  5.0),
]

def main():
    results = []
    for mode in ("visuals", "performance"):
        for name, g0, c0, hz, pg, pc in SCENARIOS:
            for seed in range(20):
                game = FakeGame(g0, c0, seed)
                lines = []
                cfg, s, ok = optimize(game, dict(hz=hz, g0_prior=pg, c0_prior=pc), mode, lines.append)
                T = targets(mode, hz)
                results.append((mode, name, seed, ok, len(lines)))
                if seed == 0:
                    print(f"\n[{mode}] {name}")
                    print("\n".join(lines))
                    print(f"  => fidelity {fidelity(cfg, mode):.2f}  verified={ok}  "
                          f"(target avg>={T['avg_min']:.0f} p1>={T['p1_min']:.0f})"
                          + ("" if ok else "  [best effort: reported as hardware-limited]"))
    print("\n== success rate over 20 seeds per scenario (config measured passing) ==")
    for mode in ("visuals", "performance"):
        for name, *_ in SCENARIOS:
            r = [x for x in results if x[0] == mode and x[1] == name]
            print(f"  {mode:<11} {name:<34} {sum(x[3] for x in r):>2}/{len(r)}")

if __name__ == "__main__":
    main()
