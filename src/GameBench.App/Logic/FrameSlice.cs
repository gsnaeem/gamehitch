using System.Globalization;
using System.IO;
using GameBench.Platform.Telemetry;

namespace GameBench.App;

/// <param name="Frames">End time (seconds from the start of the recording) and length of each frame, in order.</param>
/// <param name="Problem">A plain sentence saying why there are no frames; empty when there are.</param>
public sealed record FrameSliceResult(IReadOnlyList<(double End, double Ms)> Frames, string Problem);

/// <summary>A few frames around one moment, read straight from capture.csv. Only the stretch asked for is kept, and reading
/// stops after it, so it can be used where the whole recording isn't loaded.</summary>
public static class FrameSlice
{
    public const string Missing = "The frame file for this recording is missing, so single frames can't be drawn.";
    public const string Damaged = "The frame file couldn't be read, so single frames can't be drawn.";
    public const string Nothing = "The frame file has no frames for this moment. It may be damaged or cut short.";

    /// <summary>Frames of one program that were on screen between <paramref name="from"/> and <paramref name="to"/>, timed the
    /// same way as the analysis (frame times added up from the first one).</summary>
    public static FrameSliceResult Read(string path, string app, int pid, string swap, double from, double to)
    {
        var found = new List<(double, double)>();
        try
        {
            if (!File.Exists(path)) return new(found, Missing);
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16));
            string? header;
            do header = reader.ReadLine(); while (header is not null && header.Trim().Length == 0);
            if (header is null) return new(found, Damaged);
            var c = CsvColumns.FromHeader(header);
            double t = 0; bool any = false;
            while (reader.ReadLine() is { } line)
            {
                var f = line.Split(',');
                string Field(int i) => i >= 0 && i < f.Length ? f[i] : "";
                if (c.Frame >= f.Length) continue;
                var type = Field(c.Type);
                if (type.Length > 0 && type != "NotSet" && type != "Application") continue;
                if (!double.TryParse(Field(c.Frame), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) || !(ms > 0) || !double.IsFinite(ms)) continue;
                var name = Field(c.App);
                if ((name.Length == 0 ? "?" : name) != app || Field(c.Swap) != swap) continue;
                if ((int.TryParse(Field(c.Pid), out var p) ? p : 0) != pid) continue;
                t = any ? t + ms / 1000 : 0; any = true;
                if (t - ms / 1000 > to) break;
                if (t >= from) found.Add((t, ms));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return new(found, Damaged); }
        return new(found, found.Count == 0 ? Nothing : "");
    }
}
