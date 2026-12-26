using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameHitch.Core.Settings;
using GameHitch.Platform.Config;

namespace GameHitch.Platform.Recording;

/// <summary>
/// settings.json in a recording's folder: the game's settings when recording started, when it stopped and after the game
/// closed, plus the short form for the summary. Kept apart from recording.json, so neither can damage the other.
/// </summary>
/// <param name="Process">The app these settings belong to: they are ignored if another app is picked for the recording.</param>
public sealed record CapturedSettings(string Process, GameSettingsSnapshot? Start, GameSettingsSnapshot? End,
    GameSettingsSnapshot? AfterExit, SettingsSnapshot? Digest)
{
    public const int SchemaVersion = 1;
    public const string FileName = "settings.json";
    private const long MaxBytes = 1024 * 1024;

    /// <summary>The settings the recording ran with, as well as they are known.</summary>
    public GameSettingsSnapshot? Primary => HasFiles(Start) || !HasFiles(End) ? Start ?? End : End;
    /// <summary>The newest look after the start, for games that only save when they close.</summary>
    public GameSettingsSnapshot? Later => AfterExit ?? End;

    private static bool HasFiles(GameSettingsSnapshot? s) => s is { Files.Count: > 0 };

    /// <summary>Null when there is none, or it can't be read, or it is for another app.</summary>
    public static CapturedSettings? Read(string recordingDir, string? process = null)
    {
        try
        {
            var path = Path.Combine(recordingDir, FileName);
            if (!File.Exists(path) || new FileInfo(path).Length > MaxBytes) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (JsonNode.Parse(stream) is not JsonObject root || (int?)root["schemaVersion"] != SchemaVersion) return null;
            GameSettingsSnapshot? Snapshot(string name) => root[name] is JsonObject o ? SnapshotBuilder.FromJson(o.ToJsonString()) : null;
            var result = new CapturedSettings((string?)root["process"] ?? "", Snapshot("start"), Snapshot("end"), Snapshot("afterExit"),
                root["digest"] is JsonObject d ? d.Deserialize<SettingsSnapshot>() : null);
            return process is null || result.Process.Equals(process, StringComparison.OrdinalIgnoreCase) ? result : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) { return null; }
    }

    /// <summary>Atomic: a crash leaves the old file or the new one.</summary>
    public void Write(string recordingDir)
    {
        static JsonNode? Node(GameSettingsSnapshot? s) => s is null ? null : JsonNode.Parse(SnapshotBuilder.ToJson(s));
        var root = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion, ["process"] = Process, ["start"] = Node(Start), ["end"] = Node(End),
            ["afterExit"] = Node(AfterExit), ["digest"] = Digest is null ? null : JsonSerializer.SerializeToNode(Digest),
        };
        var bytes = new UTF8Encoding(false).GetBytes(root.ToJsonString());
        RecordingStore.WriteAtomic(Path.Combine(recordingDir, FileName), fs => fs.Write(bytes));
    }
}
