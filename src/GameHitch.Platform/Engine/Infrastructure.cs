using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameHitch.Core;

namespace GameHitch.Platform.Engine;

public static class Elevation
{
    public static bool IsElevated() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    public static bool InPerformanceLogUsers() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(new SecurityIdentifier("S-1-5-32-559"));
    public static bool CanRunPresentMonDirectly() => IsElevated() || InPerformanceLogUsers();

    /// <summary>One UAC prompt; takes effect after the user signs out and back in.</summary>
    public static bool AddCurrentUserToPerformanceLogUsers()
    {
        var user = WindowsIdentity.GetCurrent().Name;
        try
        {
            var psi = new ProcessStartInfo("net.exe", $"localgroup \"{PerformanceLogUsersName()}\" \"{user}\" /add")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var p = Process.Start(psi); p?.WaitForExit(); return p?.ExitCode is 0 or 2;   // 2 = already a member
        }
        catch { return false; }
    }

    /// <summary>The group's name in this Windows' language (it is translated), looked up by its well-known SID.</summary>
    public static string PerformanceLogUsersName()
    {
        var account = new SecurityIdentifier("S-1-5-32-559").Translate(typeof(NTAccount)).Value;
        return account[(account.LastIndexOf('\\') + 1)..];
    }
}

public sealed class AppSettings
{
    /// <summary>One hotkey starts AND stops a recording.</summary>
    public string Hotkey { get; set; } = "CTRL+SHIFT+F9";
    /// <summary>Second global shortcut that runs a timed test (5 s lead-in, fixed length).</summary>
    public string TimedTestHotkey { get; set; } = "CTRL+SHIFT+F10";
    /// <summary>Timed test length in seconds: 30, 60 (default) or 120.</summary>
    public int TimedTestSeconds { get; set; } = TimedTestMachine.DefaultTestSeconds;
    /// <summary>Safety stop for a forgotten recording (a 2 h recording is ~250 MB).</summary>
    public int MaxRecordMinutes { get; set; } = 120;
    /// <summary>Goal the analysis is judged against: Visuals (60), Balanced (90), Performance (monitor Hz).</summary>
    public OptimizeMode Goal { get; set; } = OptimizeMode.Balanced;
    public bool ArmOnStartup { get; set; } = true;

    /// <summary>"system" (follow Windows), "dark" or "light".</summary>
    public string Theme { get; set; } = "system";
    /// <summary>The small "Recording" / "Saved" notice shown over the game.</summary>
    public bool NoticeEnabled { get; set; } = true;
    /// <summary>Keep the click-through "Recording" notice on screen until recording stops.</summary>
    public bool KeepNoticeWhileRecording { get; set; }
    /// <summary>What stays over the game while recording: "Off", "Simple" (dot and time) or "Full" (live numbers too).</summary>
    public string Overlay { get; set; } = nameof(Core.OverlayLevel.Simple);
    /// <summary>The timer switch from before <see cref="Overlay"/>: read from older settings files, never written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowNoticeTimer { get; set; }
    /// <summary>"TopLeft", "TopRight", "BottomLeft" or "BottomRight".</summary>
    public string NoticeCorner { get; set; } = "TopRight";
    public bool SoundsEnabled { get; set; } = true;
    /// <summary>0 to 100.</summary>
    public int SoundVolume { get; set; } = 60;
    /// <summary>"Closing keeps GameHitch in the tray" has been explained.</summary>
    public bool TrayHintShown { get; set; }
    public bool FirstRunDone { get; set; }
    /// <summary>Download the public list of where games keep their settings (about once a week).</summary>
    public bool LookUpSettingsLocations { get; set; } = true;
    /// <summary>Lets an approved suggestion be written to a game's settings file. Off until the player turns it on.</summary>
    public bool AllowSettingChanges { get; set; }

    public static AppSettings Load()
    {
        try { return Read(File.ReadAllText(AppPaths.SettingsFile)); } catch { return new(); }
    }
    public static AppSettings Read(string json)
    {
        var s = JsonSerializer.Deserialize<AppSettings>(json) ?? new();
        if (s.ShowNoticeTimer == false) s.Overlay = nameof(Core.OverlayLevel.Off);     // a hidden timer stays hidden
        s.ShowNoticeTimer = null;
        return s;
    }
    public void Save() { try { File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); } catch { } }
}
