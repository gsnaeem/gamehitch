namespace GameHitch.Platform;

public static class AppPaths
{
    /// <summary>%LOCALAPPDATA%\GameHitch, or the folder in GAMEHITCH_DATA (demo mode, tests).</summary>
    public static string Root { get; } = Directory.CreateDirectory(
        Environment.GetEnvironmentVariable("GAMEHITCH_DATA") is { Length: > 0 } custom ? custom
        : DefaultRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))).FullName;

    /// <summary>The data folder under <paramref name="localAppData"/>. The app was called GameBench before 0.1.0, so that
    /// folder is moved across once. If it cannot be moved (a file is open), it is used where it is until a later start.</summary>
    public static string DefaultRoot(string localAppData)
    {
        string root = Path.Combine(localAppData, "GameHitch"), old = Path.Combine(localAppData, "GameBench");
        if (Directory.Exists(root) || !Directory.Exists(old)) return root;
        try { Directory.Move(old, root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Directory.Exists(root) ? root : old; }
        return root;
    }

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
