using System.Globalization;
using System.Text;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Solver;
using Xunit.Abstractions;

namespace GameHitch.Tests;

/// <summary>
/// The planner against a simulated game whose true savings are not the table's. It checks the logic, not real games:
/// here savings are independent and multiply, which is also what the planner assumes.
/// </summary>
public class TargetSimulationTests(ITestOutputHelper output)
{
    private const double Hz = 240;
    private const int Games = 120;

    private sealed class Game
    {
        private readonly double _gpu, _cpu;
        private readonly Random _noise;
        public FakeTable Table { get; } = new();
        /// <summary>The real saving per step of each setting, by key.</summary>
        public Dictionary<string, double> True { get; }

        public Game(double gpuMs, double cpuMs, int seed, Func<Random, double> factor)
        {
            _gpu = gpuMs; _cpu = cpuMs;
            var rng = new Random(seed);
            True = Table.Entries.ToDictionary(e => e.Key, e => e.StepSaving * factor(rng));
            _noise = new Random(seed * 7919 + 1);
        }

        public (double Gpu, double Cpu) Work(Dictionary<string, string> settings)
        {
            double g = _gpu, c = _cpu;
            foreach (var e in Table.Entries)
            {
                double now = double.Parse(settings[e.Key], CultureInfo.InvariantCulture);
                double steps = e.Values.Count > 0 ? e.Values.Count - 1 - now : (e.Max!.Value - now) / 10;
                if (e.Affects.HasFlag(Affects.Graphics)) g *= Math.Pow(1 - True[e.Key], steps);
                if (e.Affects.HasFlag(Affects.Processor)) c *= Math.Pow(1 - True[e.Key], steps);
            }
            return (g, c);
        }

        /// <summary>What the frame rate would be, without measurement noise.</summary>
        public double Fps(Dictionary<string, string> settings)
        {
            var (g, c) = Work(settings);
            return 1000 / Math.Max(g / 0.97, c);
        }

        /// <summary>A recording of half a minute; <paramref name="scene"/> scales the work, as different play would.</summary>
        public (FrameFigures Figures, LimiterResult Limiter) Record(Dictionary<string, string> settings, double scene = 1)
        {
            var (g, c) = Work(settings);
            var rows = new List<FrameRow>();
            for (double t = 0; t < 30;)
            {
                double gpu = g * scene * Math.Exp(Gauss(0.05)), cpu = c * scene * Math.Exp(Gauss(0.05));
                double ms = Math.Max(gpu / 0.97, cpu);
                t += ms / 1000;
                rows.Add(new FrameRow(t, ms, gpu, cpu, 0, 0, 0, 0, 0.1f));
            }
            return (FrameFigures.From(rows), Limiter.Assess(rows, Hz));
        }

        private double Gauss(double sd) => sd * Math.Sqrt(-2 * Math.Log(1 - _noise.NextDouble())) * Math.Cos(2 * Math.PI * _noise.NextDouble());

        public TargetPlan Plan(double target, Dictionary<string, string> settings, IReadOnlyList<MeasuredSaving>? measured = null)
        {
            var (figures, limiter) = Record(settings);
            return TargetPlanner.Plan(new TargetRequest
            {
                TargetFps = target, Frames = figures, Limiter = limiter, Table = Table,
                Settings = FakeTable.Snapshot(settings), Measured = measured ?? Array.Empty<MeasuredSaving>(),
            });
        }

        /// <summary>One timed test per setting, that setting lowered all the way, each against the top: then calibrate.</summary>
        public IReadOnlyList<MeasuredSaving> Calibrate(double sceneSpread, int seed)
        {
            var rng = new Random(seed);
            var day = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            CalibrationRun Run(string id, int minute, Dictionary<string, string> s)
            {
                var (figures, limiter) = Record(s, Math.Exp(sceneSpread * (2 * rng.NextDouble() - 1)));
                return new CalibrationRun
                {
                    Test = new TimedTestRecord(id, day.AddMinutes(minute), "fake:1", "game.exe", 30, 30, true),
                    Frames = figures, Limiter = limiter.Verdict, CappedShare = limiter.Shares.Capped, Settings = FakeTable.Snapshot(s),
                };
            }
            var runs = new List<CalibrationRun> { Run("top", 0, Table.Top()) };
            int i = 1;
            foreach (var e in Table.Entries)
            {
                var s = Table.Top();
                s[e.Key] = e.Values.Count > 0 ? "0" : e.Min!.Value.ToString(CultureInfo.InvariantCulture);
                runs.Add(Run(e.Key, i++, s));
            }
            return CalibrationFile.Empty("fake:1").With(runs, Calibration.Measure(runs, Table)).Savings(null, null);
        }
    }

    private sealed record Scenario(string Name, double Gpu, double Cpu, double Target);

    private static readonly Scenario[] Scenarios =
    {
        new("graphics limit, small gap", 20, 8, 60),
        new("graphics limit, medium gap", 25, 8, 60),
        new("graphics limit, large gap", 36, 8, 60),
        new("graphics limit, hidden processor ceiling", 25, 19, 60),
        new("processor limit, graphics well clear", 10, 21, 60),
        new("processor limit, graphics close behind", 18, 22, 60),
        new("beyond any settings", 100, 5, 120),
        // graphics settings could do it; the processor can't, which a graphics-limited recording does not show
        new("processor far too slow, hidden", 45, 30, 120),
    };

    private sealed class Tally
    {
        public int Games, Reachable, FirstHit, InThree, OutOfReach, FalseOutOfReach, FalseReachable, Unclear, InRange, Estimates, Truly;
        public double WorstShortfall, MisEstimate, WorstEstimate;
        public int Hit => FirstHit;
    }

    private static Tally Run(Scenario sc, Func<Random, double> factor, bool calibrated = false, double sceneSpread = 0.0)
    {
        var tally = new Tally();
        for (int seed = 0; seed < Games; seed++)
        {
            var game = new Game(sc.Gpu, sc.Cpu, seed, factor);
            var settings = game.Table.Top();
            var lowest = game.Table.Entries.ToDictionary(e => e.Key, e => e.Values.Count > 0 ? "0" : e.Min!.Value.ToString(CultureInfo.InvariantCulture));
            bool truly = game.Fps(lowest) >= sc.Target;
            var measured = calibrated ? game.Calibrate(sceneSpread, seed) : null;
            tally.Games++;
            if (truly) tally.Truly++;

            var plan = game.Plan(sc.Target, settings, measured);
            if (plan.Status == TargetStatus.CannotTell) tally.Unclear++;
            if (plan.Status == TargetStatus.OutOfReach) { tally.OutOfReach++; if (truly) tally.FalseOutOfReach++; }
            if (plan.Status == TargetStatus.Reachable)
            {
                tally.Reachable++;
                if (!truly) tally.FalseReachable++;
                var after = Fakes.Apply(settings, plan);
                double actual = game.Fps(after);
                if (actual >= sc.Target * 0.99) tally.FirstHit++;
                tally.WorstShortfall = Math.Max(tally.WorstShortfall, 1 - actual / sc.Target);
                var e = plan.Estimate!;
                tally.Estimates++;
                if (actual >= e.FpsLow * 0.99 && actual <= e.FpsHigh * 1.01) tally.InRange++;
                tally.MisEstimate += Math.Abs(e.Fps / actual - 1);
                tally.WorstEstimate = Math.Max(tally.WorstEstimate, Math.Abs(e.Fps / actual - 1));
            }

            // the player applies the plan, records again and asks again, up to three times
            var now = settings;
            for (int round = 0; round < 3; round++)
            {
                var next = game.Plan(sc.Target, now, measured);
                if (next.Status == TargetStatus.AlreadyMet) { tally.InThree++; break; }
                if (next.Changes.Count == 0) break;
                now = Fakes.Apply(now, next);
                if (round == 2 && game.Plan(sc.Target, now, measured).Status == TargetStatus.AlreadyMet) tally.InThree++;
            }
        }
        return tally;
    }

    private static string Row(string name, Tally t) => string.Format(CultureInfo.InvariantCulture,
        "{0,-42} can={1,3} said-reach={2,3} hit-first={3,3} met-in-3={4,3} out={5,3} false-out={6,3} false-reach={7,3} unclear={8,3} worst-short={9,3:0}% est-err={10,2:0}% worst-err={11,3:0}% in-range={12}/{13}",
        name, t.Truly, t.Reachable, t.FirstHit, t.InThree, t.OutOfReach, t.FalseOutOfReach, t.FalseReachable, t.Unclear,
        100 * t.WorstShortfall, t.Estimates > 0 ? 100 * t.MisEstimate / t.Estimates : 0, 100 * t.WorstEstimate, t.InRange, t.Estimates);

    private List<Tally> Table_(string title, Func<Random, double> factor, bool calibrated = false, double sceneSpread = 0)
    {
        var text = new StringBuilder().AppendLine($"== {title} ({Games} games per row) ==");
        var all = new List<Tally>();
        foreach (var sc in Scenarios)
        {
            var t = Run(sc, factor, calibrated, sceneSpread);
            all.Add(t);
            text.AppendLine(Row(sc.Name, t));
        }
        output.WriteLine(text.ToString());
        return all;
    }

    private static double Share(int n, int of) => of == 0 ? 1 : (double)n / of;

    [Fact]
    public void ExactEstimatesReachTheTarget()
    {
        var t = Table_("table exactly right", _ => 1);
        foreach (var i in new[] { 0, 1, 2, 4, 5 }) Assert.True(Share(t[i].InThree, t[i].Games) >= 0.99, Scenarios[i].Name);
        Assert.All(new[] { t[0], t[1], t[2], t[4], t[5] }, x => Assert.True(Share(x.FirstHit, x.Reachable) >= 0.97));
        Assert.Equal(Games, t[6].OutOfReach);
        Assert.Equal(0, t.Sum(x => x.FalseOutOfReach));
    }

    [Fact]
    public void EachSettingWrongByUpToThirtyPercent()
    {
        var t = Table_("each setting's true saving is 70-130 % of the table's", r => 0.7 + 0.6 * r.NextDouble());
        // the first plan is a coin toss near the edge; planning again from a new recording is what gets there
        foreach (var i in new[] { 0, 1, 4 }) Assert.True(Share(t[i].InThree, t[i].Games) >= 0.95, Scenarios[i].Name);
        Assert.True(Share(t[1].FirstHit, t[1].Reachable) >= 0.5);
        Assert.Equal(Games, t[6].OutOfReach);
        // the stated range holds while the graphics card or the processor is rightly named
        Assert.True(Share(t[1].InRange, t[1].Estimates) >= 0.95);
    }

    [Fact]
    public void EverySettingWeakerByThirtyPercent()
    {
        var t = Table_("every true saving is 70 % of the table's", _ => 0.7);
        Assert.True(Share(t[1].InThree, t[1].Games) >= 0.95);
        // the first plan falls short here (see the output): the range says so and planning again makes it up
        Assert.True(t[2].WorstShortfall < 0.25);
    }

    [Fact]
    public void EverySettingStrongerByThirtyPercent()
    {
        var t = Table_("every true saving is 130 % of the table's", _ => 1.3);
        foreach (var i in new[] { 0, 1, 2, 4, 5 }) Assert.True(Share(t[i].FirstHit, t[i].Reachable) >= 0.99, Scenarios[i].Name);
    }

    [Fact]
    public void CalibrationAfterOneTestPerSetting()
    {
        var wrong = (Random r) => 0.7 + 0.6 * r.NextDouble();
        var same = Table_("70-130 %, calibrated, identical play in every test", wrong, calibrated: true);
        var close = Table_("70-130 %, calibrated, play varies up to 3 % between tests", wrong, calibrated: true, sceneSpread: 0.03);
        var varied = Table_("70-130 %, calibrated, play varies up to 8 % between tests", wrong, calibrated: true, sceneSpread: 0.08);
        Assert.True(Share(close[1].InThree, close[1].Games) >= 0.9);
        Assert.True(Share(same[1].FirstHit, same[1].Reachable) >= 0.9);
        Assert.True(Share(same[2].FirstHit, same[2].Reachable) >= 0.7);
        Assert.True(Share(varied[1].InThree, varied[1].Games) >= 0.8);
    }

    [Fact]
    public void WhatThePlanCostsVisuallyComparedWithKnowingTheTruth()
    {
        var text = new StringBuilder().AppendLine("== visual cost of the first plan against a planner that knows the true savings ==");
        foreach (var sc in Scenarios.Take(6))
        {
            double planned = 0, ideal = 0; int both = 0;
            for (int seed = 0; seed < Games; seed++)
            {
                var game = new Game(sc.Gpu, sc.Cpu, seed, r => 0.7 + 0.6 * r.NextDouble());
                var (figures, limiter) = game.Record(game.Table.Top());
                var request = new TargetRequest
                {
                    TargetFps = sc.Target, Frames = figures, Limiter = limiter, Table = game.Table,
                    Settings = FakeTable.Snapshot(game.Table.Top()),
                };
                var truth = new FakeTable(game.Table.Entries.Select(e => e with { StepSaving = game.True[e.Key] }).ToArray());
                var a = TargetPlanner.Plan(request);
                var b = TargetPlanner.Plan(request with { Table = truth });
                if (a.Status != TargetStatus.Reachable || b.Status != TargetStatus.Reachable) continue;
                both++;
                planned += a.Changes.Sum(c => (int)c.VisualCost * c.Steps);
                ideal += b.Changes.Sum(c => (int)c.VisualCost * c.Steps);
            }
            text.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,-42} plan={1,5:0.0}  knowing the truth={2,5:0.0}  ({3} games)",
                sc.Name, both > 0 ? planned / both : 0, both > 0 ? ideal / both : 0, both));
        }
        output.WriteLine(text.ToString());
    }
}
