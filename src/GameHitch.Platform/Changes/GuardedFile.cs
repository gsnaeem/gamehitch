using System.Runtime.InteropServices;
using GameHitch.Core.Settings.Changes;
using GameHitch.Platform.SettingsCapture;
using Microsoft.Win32.SafeHandles;

namespace GameHitch.Platform.Changes;

/// <summary>The only code that touches a game's settings file for a change. It asks no questions about the content.</summary>
internal static class GuardedFile
{
    // Offline, recall-on-open and recall-on-data-access: a cloud placeholder that is not on this PC.
    private const FileAttributes Cloud = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint size, uint flags);

    /// <summary>Where a path really leads once links, junctions and short names are followed. Null if it can't be told.</summary>
    private static string? FinalPath(string path)
    {
        // No access rights are asked for; the second flag lets a folder be opened too.
        using var handle = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buffer = new char[4096];
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : null;
    }

    /// <summary>Whether the file may be read (and written): inside its folder, no link below it, not in the cloud only.</summary>
    public static ChangeProblem Check(SourceFile source, bool forWriting) => Check(source, forWriting, missing: false);

    /// <summary>Whether a file that is gone may be made again in its place: nothing is there, and its folder is sound.</summary>
    public static ChangeProblem CheckMissing(SourceFile source) => Check(source, forWriting: true, missing: true);

    private static ChangeProblem Check(SourceFile source, bool forWriting, bool missing)
    {
        try
        {
            var path = source.Path;
            var root = System.IO.Path.TrimEndingDirectorySeparator(source.Root);
            if (!System.IO.Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.IndexOf(':', 2) >= 0
                || !System.IO.Path.GetFullPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)
                || !path.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase)) return ChangeProblem.UnsafePath;
            if (System.IO.Path.GetFileName(path).Equals("Engine.ini", StringComparison.OrdinalIgnoreCase)) return ChangeProblem.ProtectedFile;

            if (missing)
            {
                var folder = new DirectoryInfo(System.IO.Path.GetDirectoryName(path)!);
                if (File.Exists(path) || Directory.Exists(path) || !folder.Exists) return ChangeProblem.NoFile;
                var relative = folder.FullName.Length > root.Length ? folder.FullName[root.Length..] : "";
                return (folder.Attributes & Cloud) == 0 && FinalPath(folder.FullName) is { } at && FinalPath(root) is { } top
                       && !top.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                       && at.TrimEnd('\\').Equals(top.TrimEnd('\\') + relative, StringComparison.OrdinalIgnoreCase)
                    ? ChangeProblem.None : ChangeProblem.UnsafePath;
            }

            var info = new FileInfo(path);
            if (!info.Exists) return ChangeProblem.NoFile;
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.Device | Cloud)) != 0 || info.LinkTarget is not null)
                return ChangeProblem.UnsafePath;

            // The folder itself may be redirected (Documents moved to another drive); nothing below it may be.
            if (FinalPath(path) is not { } real || FinalPath(root) is not { } realRoot || real.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                || !real.Equals(realRoot.TrimEnd('\\') + path[root.Length..], StringComparison.OrdinalIgnoreCase))
                return ChangeProblem.UnsafePath;

            return forWriting && info.IsReadOnly ? ChangeProblem.ReadOnlyFile : ChangeProblem.None;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ChangeProblem.UnsafePath;
        }
    }

    /// <summary>The whole file, or null if it can't be read or is too large. Waits briefly for a program holding it.</summary>
    public static byte[]? Read(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > SettingEdit.MaxBytes) return null;
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                return bytes;
            }
            catch (FileNotFoundException) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 5) return null;
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>A new file beside the target, flushed to disk, so that it can take the target's place in one step.</summary>
    public static string WriteBeside(string target, byte[] bytes)
    {
        var temp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(target)!, $".{System.IO.Path.GetFileName(target)}.{Guid.NewGuid():N}.gamehitch.tmp");
        try
        {
            using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        catch { Delete(temp); throw; }
        return temp;
    }

    public static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
