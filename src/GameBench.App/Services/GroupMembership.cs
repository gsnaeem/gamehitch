using System.Runtime.InteropServices;
using System.Security.Principal;

namespace GameBench.App;

/// <summary>Is the user in "Performance Log Users" on paper? (The running session only learns about it after signing out.)</summary>
public static class GroupMembership
{
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetLocalGroups(string? server, string user, int level, int flags, out IntPtr buffer, int maxLength, out int read, out int total);
    [DllImport("netapi32.dll")] private static extern int NetApiBufferFree(IntPtr buffer);

    public static bool ListedAsPerformanceLogUser()
    {
        try
        {
            var group = ((NTAccount)new SecurityIdentifier("S-1-5-32-559").Translate(typeof(NTAccount))).Value;
            group = group[(group.IndexOf('\\') + 1)..];
            if (NetUserGetLocalGroups(null, WindowsIdentity.GetCurrent().Name, 0, 1 /* include indirect */, out var buffer, -1, out int read, out _) != 0) return false;
            try
            {
                for (int i = 0; i < read; i++)
                    if (string.Equals(Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * IntPtr.Size)), group, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            finally { NetApiBufferFree(buffer); }
        }
        catch { return false; }
    }
}
