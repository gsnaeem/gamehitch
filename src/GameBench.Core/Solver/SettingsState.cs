namespace GameBench.Core.Solver;

/// <summary>Setting id -> level index. Only settings whose current value was understood are present.</summary>
public sealed class SettingsState : Dictionary<string, int>
{
    public SettingsState() { }
    public SettingsState(IDictionary<string, int> d) : base(d) { }
    public SettingsState Clone() => new(this);
    public string Key() => string.Join(",", this.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}"));
}
