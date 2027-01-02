using System.Globalization;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;

namespace GameHitch.Core.Solver;

/// <summary>
/// Which settings to lower to reach a target average frame rate. Plain arithmetic: savings of several steps and settings
/// multiply, and of all the sets that reach the target the one with the least visual cost is taken. It only ever lowers
/// settings, and says nothing about the 1% low or stutters. Pure: no I/O.
/// </summary>
public static class TargetPlanner
{
    public const double Margin = 0.05, TableUncertainty = 0.30, MeasuredUncertainty = 0.15;
    /// <summary>
    /// One or two pairs of tests can be off by as much as the table, because play differs between tests. So until there
    /// are this many, a measured saving is blended half and half with the table's and keeps the wider range.
    /// </summary>
    public const int PairsToTrust = 3;
    /// <summary>Below that many pairs a measurement counts as at most this many times the table's figure before blending.</summary>
    public const double UntrustedMeasureLimit = 2;
    /// <summary>
    /// The most any plan claims to save on one part, all settings together. Savings of settings overlap, so multiplying
    /// many of them promises far more than a game gives. A judgement, not a measurement: it means at most 2.5 times the frame rate.
    /// </summary>
    public const double MaxTotalSaving = 0.6;
    private static readonly double MaxTotal = -Math.Log(1 - MaxTotalSaving);
    private const double MinSeconds = 5, MinFrames = 100, MetShare = 0.99, MaxStepSaving = 0.9, Eps = 1e-9;

    // A graphics-limited frame is a little longer than its graphics-busy time; the margin covers that gap.
    private const double BusyShareWhenLimiting = 1 - Margin;

    /// <summary>How much a step down shows, by rating. A judgement, not a measurement: one high step weighs like several low ones.</summary>
    private static int Weight(Rating r) => r switch { Rating.Low => 1, Rating.Medium => 3, _ => 8 };

    public static TargetPlan Plan(TargetRequest request)
    {
        double target = request.TargetFps;
        if (!(target > 0) || !double.IsFinite(target)) throw new ArgumentOutOfRangeException(nameof(request), "The target must be a positive frame rate.");

        var f = request.Frames;
        var l = request.Limiter;
        double targetMs = 1000.0 / target, budget = targetMs * (1 - Margin);
        var blank = new TargetPlan
        {
            Status = TargetStatus.CannotTell, TargetFps = target, BudgetMs = budget, CurrentFps = f.AverageFps,
            Limiter = l.Verdict, LimiterConfidence = l.Confidence, Headline = "",
        };

        TargetPlan CannotTell(CannotTellReason reason, string headline, params string[] notes) =>
            blank with { Reason = reason, Headline = headline, Notes = notes };

        if (!(f.MeanMs > 0) || f.Seconds < MinSeconds || f.Frames < MinFrames)
            return CannotTell(CannotTellReason.TooLittleData, "This recording is too short to estimate from.");

        if (f.AverageFps >= target * MetShare)
        {
            var spare = f.MeanMs > budget
                ? new[] { "There is little to spare, so heavier scenes will dip below the target." }
                : Array.Empty<string>();
            return blank with
            {
                Status = TargetStatus.AlreadyMet, Notes = spare,
                Headline = $"The average of this recording, {Fps(f.AverageFps)} FPS, already reaches {Fps(target)}.",
            };
        }

        if (l.Verdict == LimiterKind.Cap) return Capped(request, blank, budget);

        if (l.Verdict is not (LimiterKind.Gpu or LimiterKind.Cpu) || f.GpuMs is not > 0)
            return f.GpuMs is not > 0
                ? CannotTell(CannotTellReason.NoGraphicsData, "Graphics-busy time was not captured, so GameHitch can't tell what to lower.")
                : CannotTell(CannotTellReason.UnclearLimiter, "It is not clear what limited this run, so no change is suggested.",
                    "Record again in one kind of play; a timed test helps.");

        double frame = f.MeanMs, gpu = f.GpuMs.Value;
        bool cpuLimited = l.Verdict == LimiterKind.Cpu;
        // graphics limit: the cut comes from graphics-busy time, and the whole frame must end up inside the target too
        double needGpu = cpuLimited ? Need(gpu, budget) : Math.Max(Need(gpu, budget), Need(frame, targetMs));
        double needCpu = cpuLimited ? Need(frame, budget) : 0;
        double gpuCut = 1 - Math.Exp(-needGpu);
        double? cpuCut = cpuLimited ? 1 - Math.Exp(-needCpu) : null;
        blank = blank with { NeededGraphicsCut = gpuCut, NeededProcessorCut = cpuCut, ProcessorHeadroomUnknown = !cpuLimited };

        var known = TunableSetting.Read(request.Settings, request.Table);
        if (known.Count == 0)
            return blank with
            {
                Reason = CannotTellReason.NoKnownSettings,
                Headline = "GameHitch knows none of this game's settings that it could read, so it can't suggest a change.",
            };

        var candidates = known.Select(s => Candidate.From(s, request.Measured, cpuLimited)).Where(c => c.Options.Count > 0).ToList();
        var notUnderstood = known.Where(s => !s.Understood).Select(s => s.Entry.Name).ToList();

        bool beyondCap = needCpu > MaxTotal + Eps || needGpu > MaxTotal + Eps;
        var chosen = beyondCap ? null : Search(candidates, needCpu, needGpu);
        bool reachable = chosen is not null;
        if (!reachable)
        {
            // Aim for the best the settings can do instead, and take the least visual cost that gets there.
            var (allCpu, allGpu) = Lowest(candidates);
            beyondCap |= allCpu > MaxTotal || allGpu > MaxTotal;
            (allCpu, allGpu) = (Math.Min(allCpu, MaxTotal), Math.Min(allGpu, MaxTotal));
            double best = Time(frame, gpu, allCpu, allGpu, cpuLimited);
            chosen = Search(candidates,
                cpuLimited ? Math.Min(allCpu, Need(frame, best)) : 0,
                Math.Min(allGpu, cpuLimited ? Need(gpu, best * BusyShareWhenLimiting) : Need(frame, best)))
                ?? new List<(Candidate, Option)>();
        }

        var changes = chosen!.Select(x => Change(x.Item1, x.Item2))
            .OrderByDescending(c => Math.Max(c.GraphicsSaving, c.ProcessorSaving)).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();

        double At(double scale) => 1000.0 / Time(frame, gpu, Total(chosen!, CostPart.Processor, scale), Total(chosen!, CostPart.Graphics, scale), cpuLimited);
        var estimate = new EstimatedResult(At(0), At(-1), At(1));

        bool stale = Stale(request, known);
        var notes = new List<string>();
        if (!cpuLimited)
            notes.Add("Processor headroom is unknown, because the graphics card was the limit in this run.");
        if (reachable && estimate.FpsLow < target * MetShare)
            notes.Add($"If the savings are weaker than estimated, the result could be about {Fps(estimate.FpsLow)} FPS.");
        if (beyondCap) notes.Add($"Savings of settings overlap, so GameHitch never counts on more than {MaxTotalSaving * 100:0}% less time in all.");
        if (changes.Count > 0) notes.Add("These are estimates. Record a timed test after changing to see the real result.");
        if (l.Confidence == Confidence.Low) notes.Add("What limited this run is not certain, so the plan may aim at the wrong part.");
        if (l.Shares.Capped >= 0.2) notes.Add("A frame limit held part of this run, which makes these figures less reliable.");
        if (stale) notes.Add("The game saved different settings during or after this recording, so the starting values may be out of date.");
        if (notUnderstood.Count > 0) notes.Add($"Left alone because their value is not recognised: {string.Join(", ", notUnderstood)}.");
        if (request.SettingsFrameLimitFps is double limit && limit > 0 && limit < target * MetShare)
            notes.Add($"The game's settings have a frame limit of {Fps(limit)} FPS. Raise it too, or the target can't be reached.");
        if (l.RefreshHz > 0 && target > l.RefreshHz * 1.03) notes.Add($"The screen shows at most {Fps(l.RefreshHz)} frames a second.");

        // the caveat is part of the sentence, so that "reaches" is never shown without it
        string unless = cpuLimited ? "" : ", if the processor keeps up";
        string headline = reachable
            ? $"Estimate: {(changes.Count == 1 ? "1 change reaches" : $"{changes.Count} changes reach")} {Fps(target)} FPS{unless}."
            : changes.Count == 0
                ? $"Out of reach: no setting GameHitch knows for this game can be lowered to ease the {(cpuLimited ? "processor" : "graphics card")}."
                : $"Out of reach: with the settings GameHitch knows, the estimate is about {Fps(estimate.Fps)} FPS, not {Fps(target)}.";

        return blank with
        {
            Status = reachable ? TargetStatus.Reachable : TargetStatus.OutOfReach, Changes = changes, Estimate = estimate,
            SettingsMayBeStale = stale, NotUnderstood = notUnderstood, Headline = headline, Notes = notes,
        };
    }

    private static TargetPlan Capped(TargetRequest r, TargetPlan blank, double budget)
    {
        var l = r.Limiter;
        double target = r.TargetFps;
        if (l.CapFps is not double cap || target <= cap * 1.01)
            return blank with
            {
                Reason = CannotTellReason.CapAllowsTarget,
                Headline = "A frame limit held part of this run, but the average still fell short of the target.",
                Notes = new[] { "Turn the frame limit and V-Sync off, record again, then plan from that recording." },
            };
        var notes = new List<string>();
        if (l.CapAtRefresh && target > l.RefreshHz * 1.03)
            notes.Add($"The limit is at the screen's refresh rate: the screen shows at most {Fps(l.RefreshHz)} frames a second.");
        if (r.Frames.GpuMs > budget)
            notes.Add("The graphics card may also be too slow for the target. Record again without the limit to find out.");
        notes.Add("Lowering settings will not raise a limited frame rate.");
        return blank with
        {
            Status = TargetStatus.BlockedByCap, Notes = notes,
            Headline = $"A frame limit or V-Sync holds this game near {Fps(cap)} FPS. Raise or remove it to aim for {Fps(target)}.",
        };
    }

    private static string Fps(double v) => v.ToString("0", CultureInfo.InvariantCulture);

    /// <summary>The cut needed to get from <paramref name="have"/> to <paramref name="want"/> ms, as -ln of the share left.</summary>
    private static double Need(double have, double want) => have > want ? Math.Log(have / want) : 0;

    /// <summary>The estimated frame time after savings given as -ln of the share of each part that is left.</summary>
    private static double Time(double frame, double gpu, double cpuSaved, double gpuSaved, bool cpuLimited)
    {
        (cpuSaved, gpuSaved) = (Math.Min(cpuSaved, MaxTotal), Math.Min(gpuSaved, MaxTotal));
        return cpuLimited
            ? Math.Min(frame, Math.Max(frame * Math.Exp(-cpuSaved), gpu * Math.Exp(-gpuSaved) / BusyShareWhenLimiting))
            : frame * Math.Exp(-gpuSaved);
    }

    // ---------------------------------------------------------------- candidates

    private sealed record Option(double Position, double Steps, int Cost, double Cpu, double Gpu);

    private sealed record Candidate(TunableSetting Setting, double GpuStep, double CpuStep, int GpuPairs, int CpuPairs, List<Option> Options)
    {
        public static Candidate From(TunableSetting s, IReadOnlyList<MeasuredSaving> measured, bool cpuLimited)
        {
            (double Saving, int Pairs) Per(CostPart part, Affects flag)
            {
                if ((s.Entry.Affects & flag) == 0) return (0, 0);
                var m = measured.FirstOrDefault(x => x.Part == part && x.Engine == s.Engine
                    && x.Key.Equals(s.Key, StringComparison.OrdinalIgnoreCase) && x.Section.Equals(s.Section, StringComparison.OrdinalIgnoreCase));
                double v = m is null ? s.Entry.StepSaving
                    : m.Pairs >= PairsToTrust ? m.StepSaving
                    : (Math.Min(m.StepSaving, UntrustedMeasureLimit * s.Entry.StepSaving) + s.Entry.StepSaving) / 2;
                return (v > 0 ? Math.Min(v, MaxStepSaving) : 0, m?.Pairs ?? 0);
            }
            var (gpu, gpuPairs) = Per(CostPart.Graphics, Affects.Graphics);
            var (cpu, cpuPairs) = Per(CostPart.Processor, Affects.Processor);

            var options = new List<Option>();
            // a setting that cannot ease the limiting part is never offered
            if (gpu > 0 || (cpuLimited && cpu > 0))
                foreach (var (position, steps) in s.LowerPositions())
                {
                    int k = (int)Math.Ceiling(steps - 1e-6);
                    // each further step on one setting weighs half a step more, which spreads a cut over several settings;
                    // the 1 per setting prefers fewer settings between otherwise equal sets
                    int cost = 100 * Weight(s.Entry.VisualCost) * k * (k + 3) + 1;
                    options.Add(new Option(position, steps, cost, -steps * Math.Log(1 - cpu), -steps * Math.Log(1 - gpu)));
                }
            return new Candidate(s, gpu, cpu, gpuPairs, cpuPairs, options);
        }
    }

    private static (double Cpu, double Gpu) Lowest(List<Candidate> all) =>
        (all.Sum(c => c.Options[^1].Cpu), all.Sum(c => c.Options[^1].Gpu));

    /// <summary>The savings of the chosen set on one part, with each saving scaled down (-1), as estimated (0) or up (+1).</summary>
    private static double Total(List<(Candidate, Option)> chosen, CostPart part, double direction) => chosen.Sum(x =>
    {
        var (c, o) = x;
        bool graphics = part == CostPart.Graphics;
        double step = graphics ? c.GpuStep : c.CpuStep;
        double off = (graphics ? c.GpuPairs : c.CpuPairs) >= PairsToTrust ? MeasuredUncertainty : TableUncertainty;
        return -o.Steps * Math.Log(1 - Math.Min(MaxStepSaving, step * (1 + direction * off)));
    });

    private static PlannedChange Change(Candidate c, Option o)
    {
        var s = c.Setting;
        var from = s.Describe(s.Position);
        var to = s.Describe(o.Position);
        int pairs = Math.Max(c.GpuPairs, c.CpuPairs);
        return new PlannedChange(s.File, s.Engine, s.Section, s.Key, s.Entry.Name, from.Raw, from.Label, to.Raw, to.Label, o.Steps,
            1 - Math.Exp(-o.Gpu), 1 - Math.Exp(-o.Cpu), s.Entry.VisualCost, pairs, s.Entry.Source);
    }

    private static bool Stale(TargetRequest r, List<TunableSetting> known)
    {
        if (r.LaterSettings is null) return false;
        var later = TunableSetting.Read(r.LaterSettings, r.Table);
        return known.Any(k => later.Any(x => x.Engine == k.Engine && x.Section.Equals(k.Section, StringComparison.OrdinalIgnoreCase)
            && x.Key.Equals(k.Key, StringComparison.OrdinalIgnoreCase) && !SettingsComparer.SameValue(x.Raw, k.Raw)));
    }

    // ---------------------------------------------------------------- search

    /// <param name="Cpu">Saved so far, counted only up to what is needed.</param>
    private sealed record State(int Cost, double Cpu, double Gpu, double Raw, Link? Chosen);
    private sealed record Link(Candidate Candidate, Option Option, Link? Next);

    /// <summary>
    /// The least visual cost that saves both amounts, or null when none does. Keeps, after each setting, only the partial
    /// sets that no cheaper one matches on both parts, so the answer is the true minimum without trying every combination.
    /// </summary>
    private static List<(Candidate, Option)>? Search(List<Candidate> candidates, double needCpu, double needGpu)
    {
        var states = new List<State> { new(0, 0, 0, 0, null) };
        var all = states[0];                                                           // everything at its lowest so far
        State Add(State s, Candidate c, Option o) => new(s.Cost + o.Cost, Math.Min(needCpu, s.Cpu + o.Cpu), Math.Min(needGpu, s.Gpu + o.Gpu),
            s.Raw + o.Cpu + o.Gpu, new Link(c, o, s.Chosen));
        foreach (var c in candidates)
        {
            var next = new List<State>(states);
            foreach (var s in states)
            {
                if (s.Cpu >= needCpu - Eps && s.Gpu >= needGpu - Eps) continue;        // already there: more only costs more
                foreach (var o in c.Options) next.Add(Add(s, c, o));
            }
            states = Prune(next, 1e-9);
            // very long tables: treat near-equal savings as equal so the search stays small
            for (double grid = 0.002; states.Count > 3000; grid *= 2) states = Prune(states, grid);
            // kept whatever the rounding drops, so that a set that can be reached is never reported out of reach
            all = Add(all, c, c.Options[^1]);
            states.Add(all);
        }

        var best = states.Where(s => s.Cpu >= needCpu - Eps && s.Gpu >= needGpu - Eps)
            .OrderBy(s => s.Cost).ThenByDescending(s => s.Raw).FirstOrDefault();
        if (best is null) return null;
        var result = new List<(Candidate, Option)>();
        for (var l = best.Chosen; l is not null; l = l.Next) result.Add((l.Candidate, l.Option));
        return result;
    }

    private static List<State> Prune(List<State> states, double grid)
    {
        var kept = new List<State>();
        var front = new List<(double Cpu, double Gpu)>();
        foreach (var s in states.OrderBy(s => s.Cost).ThenByDescending(s => s.Cpu).ThenByDescending(s => s.Gpu).ThenByDescending(s => s.Raw))
        {
            bool beaten = false;
            foreach (var (cpu, gpu) in front)
                if (cpu >= s.Cpu - grid && gpu >= s.Gpu - grid) { beaten = true; break; }
            if (beaten) continue;
            front.RemoveAll(p => p.Cpu <= s.Cpu && p.Gpu <= s.Gpu);
            front.Add((s.Cpu, s.Gpu));
            kept.Add(s);
        }
        return kept;
    }
}
