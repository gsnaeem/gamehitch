using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Solver;

namespace GameHitch.Tests;

/// <summary>A made-up game's table and settings file. None of these numbers describe a real game.</summary>
internal sealed class FakeTable : ITuningTable
{
    public const string Engine = "fake", Section = "Graphics", File = "{Documents}/Fake/settings.ini";

    public List<TuningEntry> Entries { get; }

    public FakeTable(params TuningEntry[] entries) => Entries = entries.Length > 0 ? entries.ToList() : Standard();

    public TuningEntry? Find(string engine, string section, string key) => Entries.FirstOrDefault(e => e.Engine == engine
        && e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
        && (e.Section is null || e.Section.Equals(section, StringComparison.OrdinalIgnoreCase)));

    public static TuningEntry Choice(string key, string name, Affects affects, Rating visual, double saving, int values = 4) =>
        new(Engine, Section, key, name,
            new[] { "Low", "Medium", "High", "Ultra", "Max", "Extreme" }.Take(values).Select((l, i) => new TuningValue(i.ToString(), l)).ToList(),
            affects, Rating.Medium, visual, saving, "made up for tests");

    public static TuningEntry Number(string key, string name, Affects affects, Rating visual, double saving, double min, double max) =>
        new(Engine, Section, key, name, Array.Empty<TuningValue>(), affects, Rating.High, visual, saving, "made up for tests", min, max);

    public static List<TuningEntry> Standard() => new()
    {
        Number("RenderScale", "Render scale", Affects.Graphics, Rating.High, 0.11, 50, 100),
        Choice("Shadows", "Shadows", Affects.Graphics | Affects.Processor, Rating.Medium, 0.09),
        Choice("Lighting", "Global illumination", Affects.Graphics, Rating.Medium, 0.12),
        Choice("Reflections", "Reflections", Affects.Graphics, Rating.Low, 0.06),
        Choice("Effects", "Effects", Affects.Graphics, Rating.Low, 0.04),
        Choice("AntiAliasing", "Anti-aliasing", Affects.Graphics, Rating.Medium, 0.03),
        Choice("ViewDistance", "View distance", Affects.Processor, Rating.Medium, 0.10),
        Choice("Crowds", "Crowd density", Affects.Processor, Rating.Low, 0.08),
        Choice("Foliage", "Foliage", Affects.Processor | Affects.Graphics, Rating.Low, 0.05),
        Choice("Textures", "Textures", Affects.GraphicsMemory, Rating.High, 0.05),
    };

    /// <summary>Everything at its highest.</summary>
    public Dictionary<string, string> Top() => Entries.ToDictionary(e => e.Key,
        e => e.Values.Count > 0 ? e.Values[^1].Raw : (e.Max ?? 100).ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static GameSettingsSnapshot Snapshot(IReadOnlyDictionary<string, string> values, string file = File) => new()
    {
        GameId = "fake:1",
        Files =
        {
            new SettingsFile
            {
                Label = file, Engine = Engine, Status = SettingsFileStatus.Read, Rank = 0,
                Entries = values.Select(v => new SettingEntry(Section, v.Key, v.Value)).ToList(),
            },
        },
    };
}

internal static class Fakes
{
    public static LimiterResult Limiter(LimiterKind kind, Confidence confidence = Confidence.High, double? capFps = null, double hz = 165) =>
        new(kind, confidence, null, null, 0.9, new LimiterShares(0, 0, 0, 0), false, capFps) { RefreshHz = hz };

    /// <summary>Sixty seconds of steady play at one frame time.</summary>
    public static FrameFigures Figures(double frameMs, double? gpuMs) => new((int)(60000 / frameMs), 60, frameMs, gpuMs);

    public static TargetRequest Request(FakeTable table, double target, double frameMs, double? gpuMs, LimiterKind kind,
                                        Dictionary<string, string>? settings = null) => new()
    {
        TargetFps = target, Table = table, Frames = Figures(frameMs, gpuMs), Limiter = Limiter(kind),
        Settings = FakeTable.Snapshot(settings ?? table.Top()),
    };

    public static Dictionary<string, string> Apply(Dictionary<string, string> settings, TargetPlan plan)
    {
        var after = new Dictionary<string, string>(settings);
        foreach (var c in plan.Changes)
        {
            Assert.Equal(after[c.Key], c.FromRaw);
            after[c.Key] = c.ToRaw;
        }
        return after;
    }
}
