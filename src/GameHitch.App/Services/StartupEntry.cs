using Microsoft.Win32;

namespace GameHitch.App;

/// <summary>"Start with Windows": the current user's Run key. No service, no scheduled task, no admin.</summary>
public interface IStartup
{
    bool Enabled { get; }
    void Set(bool enabled);
}

public sealed class RunKeyStartup : IStartup
{
    public const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "GameHitch", BackgroundArg = "--background";

    public static string Command(string exe) => $"\"{exe}\" {BackgroundArg}";

    public bool Enabled
    {
        get
        {
            try { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue(Name) is string; }
            catch { return false; }
        }
    }

    public void Set(bool enabled)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        if (enabled) k.SetValue(Name, Command(Environment.ProcessPath ?? throw new InvalidOperationException("The app's location is unknown.")));
        else k.DeleteValue(Name, throwOnMissingValue: false);
    }
}
