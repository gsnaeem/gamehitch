using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GameHitch.Platform.SettingsCapture;

/// <summary>The folders rules may start from. Null entries are unavailable and their rules are skipped.</summary>
public sealed record UserFolders(string? UserProfile, string? Documents, string? SavedGames, string? LocalAppData, string? AppData, string? LocalLow)
{
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    private static string? Known(string id)
    {
        try
        {
            var guid = new Guid(id);
            int hr = SHGetKnownFolderPath(in guid, 0, IntPtr.Zero, out var p);
            try { return hr == 0 ? Marshal.PtrToStringUni(p) : null; }
            finally { Marshal.FreeCoTaskMem(p); }
        }
        catch { return null; }
    }

    public static UserFolders FromSystem() => new(
        Known("5E6C858F-0E22-4760-9AFE-EA3317B67173"),     // Profile
        Known("FDD39AD0-238F-46AF-ADB4-6C85480369C7"),     // Documents
        Known("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4"),     // Saved Games
        Known("F1B32785-6FBA-4FCF-9D55-7B8E7F157091"),     // LocalAppData
        Known("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D"),     // RoamingAppData
        Known("A520A1A4-1780-4FF6-BD18-167343C5AF16"));    // LocalAppDataLow
}

/// <summary>Read-only view of HKEY_CURRENT_USER.</summary>
public interface ICurrentUserRegistry
{
    IReadOnlyList<(string Name, object? Value)>? Read(string subKey);
}

public sealed class CurrentUserRegistry : ICurrentUserRegistry
{
    public IReadOnlyList<(string Name, object? Value)>? Read(string subKey)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
        if (key is null) return null;
        var list = new List<(string, object?)>();
        foreach (var name in key.GetValueNames().Take(5000))
        {
            object? v = null;
            try { v = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames); }
            catch { }
            list.Add((name, v));
        }
        return list;
    }
}
