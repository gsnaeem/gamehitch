using System.Runtime.CompilerServices;

namespace GameBench.Tests;

/// <summary>Runs before anything touches AppPaths: all app data (recordings, captures, logs) goes to a throwaway folder, never the real %LOCALAPPDATA%\GameBench.</summary>
internal static class TestInit
{
    [ModuleInitializer]
    internal static void Init()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gb-tests-data-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("GAMEBENCH_DATA", dir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(dir, true); } catch { } };
    }
}
