namespace GameBench.Platform;

public static class AppPaths
{
    /// <summary>%LOCALAPPDATA%\GameBench, or the folder in GAMEBENCH_DATA (demo mode, tests).</summary>
    public static string Root { get; } = Directory.CreateDirectory(
        Environment.GetEnvironmentVariable("GAMEBENCH_DATA") is { Length: > 0 } custom ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameBench")).FullName;

    public static string Captures => Sub("captures");
    public static string Recordings => Sub("recordings");
    public static string Backups => Sub("backups");
    public static string Runs => Sub("runs");
    public static string UserProfiles => Sub("profiles");
    public static string Logs => Sub("logs");
    public static string SettingsFile => Path.Combine(Root, "settings.json");

    /// <summary>Folder the app was installed to (PresentMon.exe and profiles/ live next to the exe).</summary>
    public static string AppDir => AppContext.BaseDirectory;
    public static string BundledProfiles => Path.Combine(AppDir, "profiles");
    public static string PresentMonExe
    {
        get
        {
            var p = Path.Combine(AppDir, "PresentMon.exe");
            if (File.Exists(p)) return p;
            var dev = Path.Combine(AppDir, "tools", "PresentMon", "PresentMon.exe");
            return File.Exists(dev) ? dev : p;
        }
    }

    private static string Sub(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;

    public static string Safe(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ':' ? '_' : c));
}
