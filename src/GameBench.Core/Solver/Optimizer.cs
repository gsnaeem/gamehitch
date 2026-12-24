using GameBench.Core.Profiles;

namespace GameBench.Core.Solver;

/// <summary>Setting id -> level index. Only settings whose current value was understood are present.</summary>
public sealed class SettingsState : Dictionary<string, int>
{
    public SettingsState() { }
    public SettingsState(IDictionary<string, int> d) : base(d) { }
    public SettingsState Clone() => new(this);
    public string Key() => string.Join(",", this.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}"));
}

public sealed record PlanStep(string SettingId, string Label, string FromLabel, string ToLabel);

/// <summary>
/// Predictive cost model. Every measured run becomes an anchor (shape, measured ms) taken straight from
/// GPUBusy / CPUBusy; a prediction scales from the nearest anchor in shape space, so a mis-authored profile
/// is corrected by measurement. CPUBusy from capped runs is not trusted.
/// </summary>
public sealed class CostModel
{
    private readonly GameProfile _p;
    private readonly List<(double shape, double ms)> _gpu = new(), _cpu = new();
    public double Tail { get; private set; } = 1.25;
    public bool HasData => _gpu.Count > 0;

    public CostModel(GameProfile p) => _p = p;

    public double Shape(SettingsState cfg, bool gpu)
    {
        double saved = 0;
        foreach (var s in _p.Settings)
        {
            if (!cfg.TryGetValue(s.Id, out int l)) continue;
            double w = gpu ? s.Impact.Gpu : s.Impact.Cpu;
            double c0 = s.Levels[0].CostFactor;
            if (w <= 0 || c0 >= 1) continue;
            saved += w * (1 - s.Levels[l].CostFactor) / (1 - c0);
        }
        return Math.Max(0.05, 1 - saved);
    }

    public void Observe(SettingsState cfg, RunSummary s)
    {
        if (s.HasGpuBusy) _gpu.Add((Shape(cfg, true), s.GpuMs));
        if (!s.Capped) _cpu.Add((Shape(cfg, false), s.CpuMs));
        Tail = s.P99Ms / s.MeanMs;
    }

    private static double At(List<(double shape, double ms)> a, double sh)
    {
        if (a.Count == 0) return 0;
        var n = a.MinBy(x => Math.Abs(x.shape - sh));
        return n.ms * sh / n.shape;
    }

    public (double gpuMs, double cpuMs) Parts(SettingsState cfg) => (At(_gpu, Shape(cfg, true)), At(_cpu, Shape(cfg, false)));

    public (double meanMs, double p99Ms) Predict(SettingsState cfg)
    {
        var (g, c) = Parts(cfg);
        double m = Math.Max(g, c) * 1.02;
        return (m, m * Tail);
    }

    public bool Fits(SettingsState cfg, Targets t, double safety)
    {
        var (m, p99) = Predict(cfg);
        return 1000 / m >= t.AvgMin * (1 + safety / 2) && 1000 / p99 >= t.P1Min * (1 + safety);
    }
}

/// <summary>
/// Closed-loop optimiser state for one game + mode. Call Observe() after every measured run, then Next() for the
/// config to try — or null when there is nothing better to try. Mirrors prototype/solver_sim.py (validated there).
/// </summary>
public sealed class Optimizer
{
    public const double Safety0 = 0.04, SafetyStep = 0.03, Noise = 0.03;

    private readonly GameProfile _p;
    private readonly OptimizeMode _mode;
    private readonly HashSet<string> _tried = new();
    private readonly List<(SettingsState cfg, RunSummary s)> _passed = new();
    private double _safety = Safety0;

    public Targets Targets { get; }
    public CostModel Model { get; }
    public List<(SettingsState cfg, RunSummary s, bool ok)> History { get; } = new();
    public (SettingsState cfg, RunSummary s)? Best { get; private set; }
    public (SettingsState cfg, RunSummary s)? Closest { get; private set; }
    /// <summary>The user's own settings (first observation) — the baseline everything is compared to.</summary>
    public (SettingsState cfg, RunSummary s)? Baseline { get; private set; }

    public Optimizer(GameProfile p, OptimizeMode mode, double refreshHz)
    {
        _p = p; _mode = mode; Model = new CostModel(p);
        Targets = Targets.For(mode, refreshHz);
    }

    /// <summary>A measured pass must clear the target by the run-to-run noise margin.</summary>
    public bool Passes(RunSummary s) =>
        s.EffAvg >= Targets.AvgMin * (1 + Noise) && s.EffP1 >= Targets.P1Min * (1 + Noise);

    public double Headroom(RunSummary s) => Math.Min(s.EffAvg / Targets.AvgMin, s.EffP1 / Targets.P1Min);

    public bool Observe(SettingsState cfg, RunSummary s)
    {
        bool ok = Passes(s);
        Baseline ??= (cfg.Clone(), s);
        History.Add((cfg.Clone(), s, ok));
        _tried.Add(cfg.Key());
        Model.Observe(cfg, s);
        if (ok)
        {
            _passed.Add((cfg.Clone(), s));
            if (Best is null || Fidelity(cfg) > Fidelity(Best.Value.cfg)) Best = (cfg.Clone(), s);
        }
        if (Closest is null || s.EffP1 > Closest.Value.s.EffP1) Closest = (cfg.Clone(), s);
        if (!ok) _safety += SafetyStep;               // model was optimistic: widen the margin
        return ok;
    }

    public SettingsState? Next()
    {
        if (!Model.HasData) return null;
        var plan = Plan();
        if (_tried.Contains(plan.Key())) return null;
        var reference = Best?.cfg;
        if (reference is not null && Fidelity(plan) <= Fidelity(reference) + 0.005) return null;
        return plan;
    }

    /// <summary>Greedy knapsack on the calibrated model: start from lowest quality and keep buying the visual gain with
    /// the best gain / predicted-p99-cost that still fits. Only settings whose current value is known are touched.</summary>
    public SettingsState Plan()
    {
        var known = (Baseline?.cfg ?? new SettingsState()).Keys.ToHashSet();
        var cfg = new SettingsState();
        foreach (var s in _p.Settings.Where(s => known.Contains(s.Id)))
            cfg[s.Id] = IsNeutral(s) || !s.Rule(_mode).LowerEligible ? Baseline!.Value.cfg[s.Id] : Pinned(s) ?? 0;

        while (true)
        {
            double baseP = Model.Predict(cfg).p99Ms;
            SettingsState? best = null; double bestScore = 0;
            foreach (var s in _p.Settings)
            {
                if (!cfg.TryGetValue(s.Id, out int l) || Pinned(s) is not null || IsNeutral(s)) continue;
                if (l >= s.Levels.Count - 1 || !s.Rule(_mode).RaiseEligible) continue;
                var trial = cfg.Clone(); trial[s.Id] = l + 1;
                if (!Model.Fits(trial, Targets, _safety)) continue;
                double gain = VisualWeight(s) * (s.Levels[l + 1].VisualFactor - s.Levels[l].VisualFactor);
                double cost = Math.Max(Model.Predict(trial).p99Ms - baseP, 0);
                double score = gain / (cost + 0.05);   // +0.05 ms: free upgrades first, no div-by-zero
                if (score > bestScore) { best = trial; bestScore = score; }
            }
            if (best is null) return cfg;
            cfg = best;
        }
    }

    public double Fidelity(SettingsState cfg)
    {
        double num = 0, den = 0;
        foreach (var s in _p.Settings)
        {
            if (!cfg.TryGetValue(s.Id, out int l)) continue;
            double w = VisualWeight(s);
            num += w * s.Levels[l].VisualFactor; den += w;
        }
        return den > 0 ? num / den : 1;
    }

    /// <summary>No modelled cost and no visual value (e.g. a frame-cap key): never changed by the planner.</summary>
    private static bool IsNeutral(ProfileSetting s) => s.Impact.Gpu <= 0 && s.Impact.Cpu <= 0 && s.Impact.Visual <= 0;

    private double VisualWeight(ProfileSetting s) => s.Impact.Visual * s.Rule(_mode).VisualWeightScale;

    /// <summary>Level index forced by a mode pin (e.g. V-Sync off), or null.</summary>
    private int? Pinned(ProfileSetting s)
    {
        var pin = s.Rule(_mode).Pin;
        if (pin is null) return null;
        int i = s.Levels.FindIndex(l => string.Equals(l.Value, pin, StringComparison.OrdinalIgnoreCase));
        return i >= 0 ? i : null;
    }

    public List<PlanStep> Diff(SettingsState from, SettingsState to) =>
        _p.Settings.Where(s => from.TryGetValue(s.Id, out var a) && to.TryGetValue(s.Id, out var b) && a != b)
            .Select(s => new PlanStep(s.Id, s.Label, LevelLabel(s, from[s.Id]), LevelLabel(s, to[s.Id]))).ToList();

    public static string LevelLabel(ProfileSetting s, int i) => s.Levels[i].Label ?? s.Levels[i].Value;
}
