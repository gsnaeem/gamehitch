namespace GameHitch.Core.Settings.Tuning;

/// <summary>The settings table the app and the MCP server use.</summary>
public static class DefaultTuning
{
    public static ITuningTable Table { get; } = TuningTable.Default;
}
