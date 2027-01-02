using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameHitch.Core.Settings.Tuning;

/// <summary>The table in tuning-table.json, embedded in this assembly. Sources and reasoning are in that file.</summary>
public sealed class TuningTable : ITuningTable
{
    private const string Resource = "GameHitch.Core.tuning-table.json";

    private static readonly Lazy<TuningTable> Shared = new(Load);

    public static TuningTable Default => Shared.Value;

    public IReadOnlyList<TuningEntry> Entries { get; }

    private TuningTable(IReadOnlyList<TuningEntry> entries) => Entries = entries;

    public TuningEntry? Find(string engine, string section, string key)
    {
        // A file the player picked, or one found through the public list, may come with no engine. Unreal 4 and 5's own
        // scalability group names it all the same. Unreal 3's "SystemSettings" is too common a name to do that for.
        if (engine.Length == 0 && section.Equals("ScalabilityGroups", StringComparison.OrdinalIgnoreCase)
            && key.StartsWith("sg.", StringComparison.OrdinalIgnoreCase)) engine = "unreal";
        return Entries.FirstOrDefault(e => e.Engine.Equals(engine, StringComparison.OrdinalIgnoreCase)
            && e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
            && (e.Section is null || e.Section.Equals(section, StringComparison.OrdinalIgnoreCase)));
    }

    private static TuningTable Load()
    {
        using var stream = typeof(TuningTable).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"{Resource} is not embedded.");
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            Converters = { new JsonStringEnumConverter() },
        };
        var entries = JsonSerializer.Deserialize<List<TuningEntry>>(stream, options)!;
        // A number setting has no "values" in the file.
        return new TuningTable(entries.Select(e => e.Values is null ? e with { Values = [] } : e).ToList().AsReadOnly());
    }
}
