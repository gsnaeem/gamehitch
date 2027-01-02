using System.Text;
using GameHitch.Core.Settings.Changes;
using GameHitch.Platform.Recording;

namespace GameHitch.Platform.Changes;

/// <summary>
/// Suggested and applied changes, one file each in "changes" under GameHitch's data folder, with the backups beside them.
/// The MCP server and the app are separate processes and share it through a lock file. Backups are whole settings files,
/// unfiltered: they stay on this PC and are never read out to anything.
/// </summary>
public sealed class ChangeStore(string dataDirectory)
{
    private const int KeepEach = 20, MaxListed = 200;
    private readonly string _folder = System.IO.Path.GetFullPath(System.IO.Path.Combine(dataDirectory, "changes"));

    private string RecordPath(string id) => System.IO.Path.Combine(_folder, id + ".json");

    /// <summary>Where the file as it was before the change is kept, or before its undo.</summary>
    public string BackupPath(string id, bool beforeUndo = false) =>
        ChangeJson.IsId(id) ? System.IO.Path.Combine(_folder, id + (beforeUndo ? ".before-undo" : ".backup"))
            : throw new ArgumentException("Not a change id.", nameof(id));

    /// <summary>Held while anything is decided and written. Null when another process keeps it for more than two seconds.</summary>
    internal IDisposable? Lock()
    {
        Directory.CreateDirectory(_folder);
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try { return new FileStream(System.IO.Path.Combine(_folder, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }
        }
        return null;
    }

    public ChangeRecord? Get(string id)
    {
        if (!ChangeJson.IsId(id)) return null;
        try
        {
            var info = new FileInfo(RecordPath(id));
            if (!info.Exists || info.Length > ChangeJson.MaxBytes) return null;
            var record = ChangeJson.Read(File.ReadAllText(info.FullName));
            return record?.Proposal.Id == id ? record : null;      // the file name decides which backup belongs to it
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Newest first. Files that cannot be read as a change are left out.</summary>
    public IReadOnlyList<ChangeRecord> All()
    {
        try
        {
            if (!Directory.Exists(_folder)) return Array.Empty<ChangeRecord>();
            return new DirectoryInfo(_folder).EnumerateFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).Take(MaxListed)
                .Select(f => Get(System.IO.Path.GetFileNameWithoutExtension(f.Name))).OfType<ChangeRecord>()
                .OrderByDescending(r => r.Proposal.CreatedUtc).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<ChangeRecord>(); }
    }

    internal void Save(ChangeRecord record)
    {
        Directory.CreateDirectory(_folder);
        var bytes = new UTF8Encoding(false).GetBytes(ChangeJson.Write(record));
        RecordingStore.WriteAtomic(RecordPath(record.Proposal.Id), fs => fs.Write(bytes));
    }

    /// <summary>Writes the backup and reads it back; throws unless it holds exactly these bytes.</summary>
    internal void SaveBackup(string id, byte[] bytes, bool beforeUndo = false)
    {
        Directory.CreateDirectory(_folder);
        var path = BackupPath(id, beforeUndo);
        RecordingStore.WriteAtomic(path, fs => fs.Write(bytes));
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) throw new IOException("The backup did not read back.");
    }

    internal byte[]? ReadBackup(string id)
    {
        try
        {
            var info = new FileInfo(BackupPath(id));
            return info.Exists && info.Length <= SettingEdit.MaxBytes ? File.ReadAllBytes(info.FullName) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Keeps the newest changes that can still be undone, and as many others; older ones go with their backups.</summary>
    internal void Prune()
    {
        foreach (var group in All().GroupBy(r => r.State is ChangeState.Applied or ChangeState.Applying))
            foreach (var old in group.Skip(KeepEach))
                try
                {
                    var id = old.Proposal.Id;
                    File.Delete(BackupPath(id));
                    File.Delete(BackupPath(id, beforeUndo: true));
                    File.Delete(RecordPath(id));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
