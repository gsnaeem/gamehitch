using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GameHitch.App;

/// <summary>
/// Reads and writes text config files safely: preserves encoding (UTF-8, UTF-8 BOM, UTF-16 LE/BE) and line endings,
/// refuses read-only or concurrently modified files, backs up before changing, and writes to a temp file then replaces.
/// </summary>
internal static class ConfigFileIO
{
    public const string BackupSuffix = ".gamehitch.bak";

    public sealed record Snapshot(
        string Path,
        bool Exists,
        string Text,
        Encoding Encoding,
        string NewLine,
        byte[]? Sha256,
        bool IsReadOnly);

    public sealed class ConfigFileException(string message) : Exception(message);

    public static Snapshot Read(string path)
    {
        if (!File.Exists(path))
            return new Snapshot(path, false, "", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), "\n", null, false);

        var attrs = File.GetAttributes(path);
        bool readOnly = (attrs & FileAttributes.ReadOnly) != 0;

        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigFileException("GameHitch couldn't read the settings file. Check that it isn't locked and try again.");
        }

        var (encoding, text) = Decode(bytes);
        var hash = SHA256.HashData(bytes);
        string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n"
                  : text.Contains('\n') ? "\n"
                  : Environment.NewLine;

        return new Snapshot(path, true, text, encoding, nl, hash, readOnly);
    }

    public static (Encoding Encoding, string Text) Decode(byte[] bytes)
    {
        Encoding encoding;
        int preamble;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
            preamble = 3;
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            preamble = 2;
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            encoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
            preamble = 2;
        }
        else
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            preamble = 0;
        }

        try
        {
            var text = encoding.GetString(bytes, preamble, bytes.Length - preamble);
            return (encoding, text);
        }
        catch (DecoderFallbackException)
        {
            throw new ConfigFileException("The settings file uses an encoding GameHitch can't safely edit. Use Copy setup instead.");
        }
    }

    public static byte[] Encode(Encoding encoding, string text)
    {
        var preamble = encoding.GetPreamble();
        var body = encoding.GetBytes(text);
        if (preamble.Length == 0) return body;
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    public static bool HasChanged(Snapshot before)
    {
        if (!before.Exists) return File.Exists(before.Path);
        if (!File.Exists(before.Path)) return true;
        try
        {
            var now = File.ReadAllBytes(before.Path);
            var hash = SHA256.HashData(now);
            return !CryptographicOperations.FixedTimeEquals(before.Sha256!, hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Copies the existing file to <c>&lt;path&gt;.gamehitch.bak</c> before running an external CLI command.</summary>
    public static string? BackupExisting(string path)
    {
        if (!File.Exists(path)) return null;
        var backup = path + BackupSuffix;
        try
        {
            File.Copy(path, backup, overwrite: true);
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigFileException("GameHitch couldn't back up the settings file before changing it.");
        }
    }

    public static void RestoreBackup(string backupPath, string targetPath)
    {
        try
        {
            if (File.Exists(backupPath))
                File.Copy(backupPath, targetPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // caller reports the failure plainly without leaking file contents
        }
    }

    /// <summary>
    /// Writes <paramref name="newText"/> with the snapshot's encoding to a temp file in the same folder, checks the target
    /// wasn't modified in the meantime, and atomically replaces it (backing up the previous version to <c>.gamehitch.bak</c>).
    /// </summary>
    public static void WriteAtomic(Snapshot before, string newText, bool createParentDirectory)
    {
        if (before.Exists && before.IsReadOnly)
            throw new ConfigFileException("The settings file is read-only. Change its permissions and try again.");

        var dir = Path.GetDirectoryName(before.Path);
        if (string.IsNullOrEmpty(dir))
            throw new ConfigFileException("GameHitch couldn't find the folder for that settings file.");

        if (!Directory.Exists(dir))
        {
            if (!createParentDirectory)
                throw new ConfigFileException("The agent's settings folder doesn't exist.");
            try { Directory.CreateDirectory(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ConfigFileException("GameHitch couldn't create the agent's settings folder.");
            }
        }

        if (HasChanged(before))
            throw new ConfigFileException("The settings file changed while GameHitch was working. Refresh and try again.");

        var bytes = Encode(before.Encoding, newText);
        var temp = Path.Combine(dir, $".{Path.GetFileName(before.Path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            if (HasChanged(before))
                throw new ConfigFileException("The settings file changed while GameHitch was working. Refresh and try again.");

            if (before.Exists)
            {
                var backup = before.Path + BackupSuffix;
                File.Replace(temp, before.Path, backup, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, before.Path, overwrite: false);
            }
        }
        catch (ConfigFileException) { throw; }
        catch (UnauthorizedAccessException)
        {
            throw new ConfigFileException("Windows didn't let GameHitch update the settings file. Check permissions and try again.");
        }
        catch (IOException)
        {
            throw new ConfigFileException("GameHitch couldn't save the settings file. Close the AI app if it is using it and try again.");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort cleanup */ }
        }
    }
}
