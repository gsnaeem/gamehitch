"""Scores solver_sim.optimize() against an exhaustive-search oracle over the TRUE cost model.
Needs numpy.   python prototype/oracle_eval.py"""
import sys, itertools
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent))
import numpy as np
import solver_sim as ss

def oracle(game, hz, mode):
    """Best fidelity over ALL configs under the TRUE cost model (noise-free, p99 ~ 1.2x mean)."""
    T0 = ss.targets(mode, hz); T = {k: v*(1+ss.NOISE) for k, v in T0.items()}; ids = ss.searchable(mode)
    pinned = ss.fix_pins({s: 0 for s in ss.IDS}, mode)
    lv = lambda sid: range(len(ss.S[sid]["levels"]))
    grids = np.array(list(itertools.product(*[lv(s) for s in ids])))
    def col(w, sid, res):
        L = ss.S[sid]["levels"]
        if not w[sid] or L[0]["costFactor"] >= 1: return np.zeros(len(L))
        return np.array([w[sid]*(1-l["costFactor"])/(1-L[0]["costFactor"]) for l in L])
    saved_g = sum(col(game.tg, s, "g")[grids[:, i]] for i, s in enumerate(ids))
    saved_c = sum(col(game.tc, s, "c")[grids[:, i]] for i, s in enumerate(ids))
    fixg = sum(col(game.tg, s, "g")[pinned[s]] for s in ss.IDS if s not in ids)
    fixc = sum(col(game.tc, s, "c")[pinned[s]] for s in ss.IDS if s not in ids)
    g = game.g0*np.maximum(.08, 1-saved_g-fixg); c = game.c0*np.maximum(.08, 1-saved_c-fixc)
    m = np.maximum(g, c)*1.02
    ok = (1000/m >= T["avg_min"]) & (1000/(m*1.2) >= T["p1_min"])
    fid = np.zeros(len(grids)); den = sum(ss.vis_w(s, mode) for s in ss.IDS)
    for i, s in enumerate(ids):
        sc = np.array([l["visualFactor"] for l in ss.S[s]["levels"]])
        fid += ss.vis_w(s, mode)*sc[grids[:, i]]
    fid += sum(ss.vis_w(s, mode)*ss.S[s]["levels"][pinned[s]]["visualFactor"] for s in ss.IDS if s not in ids)
    fid /= den
    return (fid[ok].max() if ok.any() else None)

for mode in ("visuals","performance"):
    print("==", mode)
    for name,g0,c0,hz,pg,pc in ss.SCENARIOS:
        feas=win=0; ratios=[]; fails=[]
        for seed in range(20):
            game = ss.FakeGame(g0,c0,seed)
            o = oracle(game,hz,mode)
            cfg,s,ok = ss.optimize(game, dict(hz=hz,g0_prior=pg,c0_prior=pc), mode, lambda x: None)
            if o is None: continue
            feas+=1
            if ok: win+=1; ratios.append(ss.fidelity(cfg,mode)/o)
            else: fails.append(seed)
        print(f"  {name:<34} feasible={feas:>2}/20 solved={win:>2}/{feas}  fidelity-vs-oracle mean={np.mean(ratios) if ratios else 0:.2f} min={min(ratios) if ratios else 0:.2f}  failed seeds={fails}")
