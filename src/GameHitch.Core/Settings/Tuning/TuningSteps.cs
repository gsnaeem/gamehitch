using System.Globalization;

namespace GameHitch.Core.Settings.Tuning;

public static class TuningSteps
{
    private const double PercentStep = 10;

    /// <summary>
    /// The raw text one step cheaper than <paramref name="currentRaw"/>: the previous listed value, or 10 points lower
    /// for a number setting (not below its minimum, and with as many decimals as the current text). Null when the value
    /// is already the cheapest or is not one the table recognises.
    /// </summary>
    public static string? NextCheaper(this TuningEntry entry, string? currentRaw)
    {
        var raw = currentRaw?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        var isNumber = TryNumber(raw, out var number);

        if (entry.Values.Count > 0)
        {
            for (int i = 0; i < entry.Values.Count; i++)
            {
                var value = entry.Values[i].Raw;
                // "3.000000" is the same value as "3".
                if (value.Equals(raw, StringComparison.OrdinalIgnoreCase)
                    || (isNumber && TryNumber(value, out var listed) && listed == number))
                    return i == 0 ? null : entry.Values[i - 1].Raw;
            }
            return null;
        }

        if (!isNumber || entry.Min is not { } min || entry.Max is not { } max || number <= min || number > max) return null;
        int point = raw.IndexOf('.');
        int decimals = point < 0 ? 0 : Math.Min(raw.Length - point - 1, 10);
        return Math.Max(min, number - PercentStep).ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    private static bool TryNumber(string text, out double number) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
}
