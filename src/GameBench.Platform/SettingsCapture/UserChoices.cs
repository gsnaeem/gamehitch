using System.Text.Json;
using System.Text.Json.Serialization;
using GameBench.Core.Settings;

namespace GameBench.Platform.SettingsCapture;

/// <summary>Where the user said a game's settings are. <paramref name="Path"/> starts with a folder token.</summary>
public sealed record ChosenFile(string Path, SettingsFormat Format);

/// <summary>The user's own choices, one small file in GameBench's data folder. It never leaves the PC.</summary>
public sealed class UserChoiceStore(string dataDirectory)
{
    private readonly string _path = System.IO.Path.Combine(dataDirectory, "settings-choices.json");
    private readonly object _gate = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private Dictionary<string, List<ChosenFile>> Read()
    {
        try
        {
            if (File.Exists(_path) && new FileInfo(_path).Length < 1024 * 1024)
                return JsonSerializer.Deserialize<Dictionary<string, List<ChosenFile>>>(File.ReadAllText(_path), Json) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    private void Write(Dictionary<string, List<ChosenFile>> all)
    {
        Directory.CreateDirectory(dataDirectory);
        File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(all, Json));
        File.Move(_path + ".tmp", _path, overwrite: true);
    }

    public IReadOnlyList<ChosenFile> Get(string gameId)
    {
        lock (_gate) return Read().GetValueOrDefault(gameId) ?? new();
    }

    public void Set(string gameId, IEnumerable<ChosenFile> files)
    {
        lock (_gate) { var all = Read(); all[gameId] = files.Take(8).ToList(); Write(all); }
    }

    public void Clear(string gameId)
    {
        lock (_gate) { var all = Read(); if (all.Remove(gameId)) Write(all); }
    }
}
