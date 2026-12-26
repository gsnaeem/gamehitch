using System.Collections.Concurrent;
using System.IO;

namespace GameHitch.App;

/// <summary>Appends to the session log on its own thread, so the window never waits for the disk.</summary>
public sealed class LogWriter : IDisposable
{
    private readonly BlockingCollection<string> _queue = new();
    private readonly Thread _thread;

    public LogWriter(string path)
    {
        _thread = new Thread(() =>
        {
            foreach (var line in _queue.GetConsumingEnumerable())
            {
                try
                {
                    var f = new FileInfo(path);
                    if (f.Exists && f.Length > 2_000_000) f.MoveTo(Path.Combine(f.DirectoryName!, $"session-{DateTime.Now:yyyyMMdd-HHmmss}.log"));
                    File.AppendAllText(path, line + Environment.NewLine);
                }
                catch { /* logging must never break the app */ }
            }
        }) { IsBackground = true, Name = "log" };
        _thread.Start();
    }

    public void Write(string line) { if (!_queue.IsAddingCompleted) try { _queue.Add(line); } catch (InvalidOperationException) { } }

    public void Dispose() { _queue.CompleteAdding(); _thread.Join(TimeSpan.FromSeconds(3)); }
}
