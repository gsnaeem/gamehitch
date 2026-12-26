using GameHitch.Core.Settings;

namespace GameHitch.Platform.SettingsCapture;

public enum FileProblem { None, NotFound, OutsideAllowedFolders, CloudOnly, Inaccessible, TooLarge, Binary, Encrypted, UnknownFormat, NoGraphicsSettings }

/// <summary>Reads one file that no rule describes: works out its format from its shape and keeps only what passes the filter.</summary>
public sealed class ConfigFileExaminer(PrivacyFilter filter)
{
    public const int MaxBytes = 2 * 1024 * 1024;

    // Offline, recall-on-open and recall-on-data-access: a cloud placeholder that reading would download.
    private const FileAttributes Cloud = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { "", ".ini", ".cfg", ".conf", ".config", ".json", ".xml", ".txt", ".lua", ".properties", ".settings", ".options", ".prefs", ".local" };

    private static readonly string[] LikelyNames = { "setting", "config", "video", "graphic", "option", "display", "render", "user", "profile", "pref" };

    public static bool IsCandidateName(string path) => Extensions.Contains(Path.GetExtension(path));

    public static bool IsCloudOnly(FileInfo info) => (info.Attributes & Cloud) != 0;

    public static string EngineHint(string tokenPath) =>
        tokenPath.Contains("/Saved/Config/", StringComparison.OrdinalIgnoreCase) ? "unreal"
        : tokenPath.EndsWith("SystemSettings.ini", StringComparison.OrdinalIgnoreCase) ? "unreal3" : "";

    /// <summary>Graphics keys that could tell two recordings apart.</summary>
    public static int GraphicsKeys(SettingsFile file) => file.Entries.Count(e => !SettingsComparer.IsNoise(e.Key));

    public (SettingsFile file, FileProblem problem) Examine(string path, string label, string engine, SettingsFormat? format = null)
    {
        var file = new SettingsFile { Label = label, Engine = engine, Format = format ?? SettingsFormat.Ini, Status = SettingsFileStatus.Inaccessible };
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (file, FileProblem.NotFound);
            file.ModifiedUtc = info.LastWriteTimeUtc;
            if (IsCloudOnly(info)) return (file, FileProblem.CloudOnly);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxBytes) { file.Status = SettingsFileStatus.TooLarge; return (file, FileProblem.TooLarge); }
            var buffer = new byte[stream.Length];
            var bytes = buffer.AsSpan(0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));

            SettingsFile? best = null;
            foreach (var candidate in format is { } f ? new[] { f } : Formats(path, bytes))
            {
                var built = SnapshotBuilder.Build(label, engine, candidate, bytes, info.LastWriteTimeUtc, filter);
                if (best is null || Better(built, best)) best = built;
                if (built.Status is SettingsFileStatus.Binary) break;
                if (built.Status == SettingsFileStatus.Read && built.Entries.Count > 0) break;
            }
            if (best is null) return (file, FileProblem.UnknownFormat);
            return (best, best.Status switch
            {
                SettingsFileStatus.Binary => Entropy(bytes) > 7.2 ? FileProblem.Encrypted : FileProblem.Binary,
                SettingsFileStatus.Read => GraphicsKeys(best) > 0 ? FileProblem.None : FileProblem.NoGraphicsSettings,
                _ => FileProblem.UnknownFormat,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (file, FileProblem.Inaccessible);
        }
    }

    private static bool Better(SettingsFile a, SettingsFile b) =>
        a.Status == SettingsFileStatus.Read && (b.Status != SettingsFileStatus.Read || a.Entries.Count > b.Entries.Count);

    /// <summary>The formats worth trying, most likely first.</summary>
    private static SettingsFormat[] Formats(string path, ReadOnlySpan<byte> bytes)
    {
        int i = bytes.Length >= 3 && bytes[0] == 0xEF ? 3 : 0;
        while (i < bytes.Length && bytes[i] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t' or 0xFF or 0xFE or 0) i++;
        char first = i < bytes.Length ? (char)bytes[i] : ' ';
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".json": return new[] { SettingsFormat.Json };
            case ".xml": return new[] { SettingsFormat.Xml };
            case ".lua": return new[] { SettingsFormat.Lua };
        }
        return first switch
        {
            '{' => new[] { SettingsFormat.Json, SettingsFormat.Lua },
            '<' => new[] { SettingsFormat.Xml },
            '"' => new[] { SettingsFormat.KeyValues, SettingsFormat.Cvar },
            '[' => new[] { SettingsFormat.Ini, SettingsFormat.Lua },
            _ => new[] { SettingsFormat.Ini, SettingsFormat.Cvar, SettingsFormat.KeyValues },
        };
    }

    /// <summary>Bits per byte; compressed and encrypted data sit close to 8.</summary>
    private static double Entropy(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 256) return 0;
        Span<int> count = stackalloc int[256];
        foreach (var b in bytes) count[b]++;
        double h = 0;
        foreach (var c in count)
            if (c > 0) { double p = (double)c / bytes.Length; h -= p * Math.Log2(p); }
        return h;
    }

    private static bool IsBackup(string folder) =>
        folder.Contains("backup", StringComparison.OrdinalIgnoreCase) || folder.Equals("old", StringComparison.OrdinalIgnoreCase)
        || folder.Equals("bak", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Candidate files in a folder, likeliest first. Links are not followed and depth and count are limited.
    /// </summary>
    public static IEnumerable<FileInfo> Files(string folder, int maxDepth = 3, int maxSeen = 2000, int take = 60)
    {
        var found = new List<FileInfo>();
        var queue = new Queue<(DirectoryInfo dir, int depth)>();
        queue.Enqueue((new DirectoryInfo(folder), 0));
        int seen = 0;
        while (queue.Count > 0 && seen < maxSeen)
        {
            var (dir, depth) = queue.Dequeue();
            try
            {
                foreach (var entry in dir.EnumerateFileSystemInfos())
                {
                    if (++seen >= maxSeen) break;
                    if (entry.LinkTarget is not null) continue;
                    if (entry is DirectoryInfo sub) { if (depth < maxDepth && !IsBackup(sub.Name)) queue.Enqueue((sub, depth + 1)); }
                    else if (entry is FileInfo f && IsCandidateName(f.Name) && f.Length is > 0 and <= MaxBytes) found.Add(f);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return found.OrderByDescending(f => LikelyNames.Any(n => f.Name.Contains(n, StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(f => f.LastWriteTimeUtc).Take(take);
    }
}
