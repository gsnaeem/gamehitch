namespace GameHitch.Core.Settings.Tuning;

/// <summary>The parts of the PC a setting usually loads.</summary>
[Flags]
public enum Affects { None = 0, Processor = 1, Graphics = 2, GraphicsMemory = 4 }

/// <summary>A rough rating, not a measurement.</summary>
public enum Rating { Low = 1, Medium = 2, High = 3 }

/// <summary>One allowed value: the text exactly as the file holds it, and what the player calls it.</summary>
public sealed record TuningValue(string Raw, string Label);

/// <summary>
/// What is known about one setting. A choice setting lists <paramref name="Values"/> from cheapest to most expensive; a
/// numeric one (render scale, say) has no values and uses <paramref name="Min"/> and <paramref name="Max"/> instead, where a
/// lower number is cheaper. <paramref name="StepSaving"/> is the estimated share of the affected part's frame time saved by
/// one step down (one value, or 10 points of a percentage), from 0 to 1.
/// </summary>
public sealed record TuningEntry(
    string Engine, string? Section, string Key, string Name, IReadOnlyList<TuningValue> Values,
    Affects Affects, Rating Cost, Rating VisualCost, double StepSaving, string Source,
    double? Min = null, double? Max = null);

public interface ITuningTable
{
    /// <summary>The entry for a key in a game's settings file, or null when it is not known.</summary>
    TuningEntry? Find(string engine, string section, string key);
}
