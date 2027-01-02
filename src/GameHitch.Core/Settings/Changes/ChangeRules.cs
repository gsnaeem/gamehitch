using System.Globalization;
using System.Text.RegularExpressions;
using GameHitch.Core.Settings.Tuning;

namespace GameHitch.Core.Settings.Changes;

/// <param name="NewRaw">The text to write; empty when there is a problem.</param>
public sealed record ValueCheck(ChangeProblem Problem, string NewRaw, string OldLabel, string NewLabel, string? Detail = null);

/// <summary>Whether the table allows a setting to go from one value to another.</summary>
public static partial class ChangeRules
{
    [GeneratedRegex("^-?[0-9]{1,9}(?:\\.(?<d>[0-9]{1,8}))?\\z")]
    private static partial Regex Plain();

    /// <summary>Whether the table knows this as a value of the setting: a listed one, or a number in its range.</summary>
    public static bool Allows(TuningEntry entry, string raw)
    {
        if (entry.Values.Count > 0) return entry.Values.Any(v => SettingsComparer.SameValue(raw, v.Raw));
        if (entry.Min is not { } min || entry.Max is not { } max || !Plain().IsMatch(raw)) return false;
        var value = (double)decimal.Parse(raw, CultureInfo.InvariantCulture);
        return value >= min && value <= max;
    }

    public static ValueCheck Check(TuningEntry entry, string current, string requested)
    {
        var inv = CultureInfo.InvariantCulture;
        ValueCheck Fail(ChangeProblem p, string? detail = null) => new(p, "", "", "", detail);
        string Label(string raw) => entry.Values.FirstOrDefault(v => v.Raw.Equals(raw, StringComparison.OrdinalIgnoreCase))?.Label ?? raw;

        var number = Plain().Match(current);
        if (entry.Values.Count > 0)
        {
            var detail = "Allowed: " + string.Join(", ", entry.Values.Select(v => $"{v.Raw} ({v.Label})")) + ".";
            if (entry.Values.FirstOrDefault(v => v.Raw == requested) is not { } wanted) return Fail(ChangeProblem.ValueNotAllowed, detail);
            if (!Allows(entry, current)) return Fail(ChangeProblem.UnknownCurrentValue);
            return SettingsComparer.SameValue(current, wanted.Raw)
                ? Fail(ChangeProblem.AlreadySet)
                : new ValueCheck(ChangeProblem.None, wanted.Raw, Label(current), wanted.Label);
        }

        if (entry.Min is not { } min || entry.Max is not { } max || !double.IsFinite(min) || !double.IsFinite(max) || min > max)
            return Fail(ChangeProblem.UnknownSetting);
        var range = $"Allowed: a number from {min.ToString(inv)} to {max.ToString(inv)}.";
        var asked = Plain().Match(requested);
        if (!asked.Success) return Fail(ChangeProblem.ValueNotAllowed, range);
        var value = decimal.Parse(requested, inv);
        if ((double)value < min || (double)value > max) return Fail(ChangeProblem.ValueNotAllowed, range);
        // Outside the range is not a value to change from: 0 for a resolution scale means the game's default.
        if (!Allows(entry, current)) return Fail(ChangeProblem.UnknownCurrentValue);

        // Written the way the game writes it: "75" replaces "100.000000" as "75.000000"; a whole number stays whole.
        int places = number.Groups["d"].Length;
        if (places == 0 && value != decimal.Truncate(value)) return Fail(ChangeProblem.ValueNotAllowed, "It takes whole numbers only.");
        var raw = value.ToString("F" + Math.Max(places, places == 0 ? 0 : asked.Groups["d"].Length), inv);
        return SettingsComparer.SameValue(current, raw) ? Fail(ChangeProblem.AlreadySet) : new ValueCheck(ChangeProblem.None, raw, current, raw);
    }
}
