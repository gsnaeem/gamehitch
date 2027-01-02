namespace GameHitch.Core.Settings.Tuning;

/// <summary>The settings table the app and the MCP server use.</summary>
public static class DefaultTuning
{
    // MERGE: this is the single place to swap in the real data: `=> TuningTable.Default;`
    public static ITuningTable Table { get; } = new EmptyTuningTable();

    private sealed class EmptyTuningTable : ITuningTable
    {
        public TuningEntry? Find(string engine, string section, string key) => null;
    }
}
