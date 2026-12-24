namespace GameBench.Core;

public enum Store { Steam, Epic, Gog, Xbox, Ea, Manual }

public enum AntiCheatKind { None, Eac, BattlEye, Vanguard, Ricochet, Vac, EaAntiCheat, Other, Unknown }

public enum OptimizeMode { Visuals, Balanced, Performance }

public enum Diagnosis { GpuBound, CpuBound, Capped, Stutter, Balanced, Undetermined }

/// <summary>1 = autonomous, 2 = assisted safe mode (user plays, we only observe via ETW), 3 = vision agent.</summary>
public enum ExecTier { Autonomous = 1, Assisted = 2, Vision = 3 }

public sealed record GameRecord
{
    public required string Id { get; init; }                 // stable: "steam:1172470"
    public required string Name { get; init; }
    public required Store Store { get; init; }
    public required string InstallDir { get; init; }
    public string StoreAppId { get; init; } = "";            // steam appid / epic AppName / gog id / xbox PFN
    public string LaunchUri { get; init; } = "";             // steam://..., com.epicgames.launcher://..., shell:AppsFolder\...
    public string? LaunchExe { get; init; }                  // absolute path when a direct launch is the only option
    public string Engine { get; set; } = "Unknown";
    public AntiCheatKind AntiCheat { get; set; } = AntiCheatKind.None;
    public List<string> AntiCheatEvidence { get; set; } = new();
    /// <summary>Exe file names inside the install dir; handed to PresentMon --process_name.</summary>
    public List<string> ExeNames { get; set; } = new();
    public string? ProfileId { get; set; }
    public bool ProfileVerified { get; set; }

    public override string ToString() => Name;
}

/// <summary>One presented frame from PresentMon (application frames only).</summary>
/// <remarks><see cref="GpuWaitMs"/> and <see cref="CpuWaitMs"/> are -1 when PresentMon gave no such value.</remarks>
public readonly record struct FrameRow(double TimeSec, double FrameMs, double GpuBusyMs, double CpuBusyMs, int SyncInterval,
                                       byte PresentMode = 0, float DisplayLatencyMs = 0, float GpuWaitMs = -1, float CpuWaitMs = -1);

/// <summary>All frames PresentMon saw for one process (name + pid), time axis = cumulative frame time.</summary>
public sealed class ProcessCapture
{
    public string Name { get; init; } = "";
    public int Pid { get; init; }
    public string Swap { get; init; } = "";
    public List<FrameRow> Frames { get; init; } = new();
    public bool HasGpuBusy { get; set; }
    public double DurationSec => Frames.Count == 0 ? 0 : Frames[^1].TimeSec;
}

/// <summary>A whole PresentMon recording: every process that presented frames, busiest first.</summary>
public sealed class CaptureSet
{
    public List<ProcessCapture> Processes { get; init; } = new();
    public List<string> PresentModes { get; init; } = new();
    public string Header { get; init; } = "";
    public int GeneratedFramesSkipped { get; init; }
}

public sealed class CaptureData
{
    public string ProcessName { get; init; } = "";
    public int ProcessId { get; init; }
    public bool HasGpuBusy { get; init; }
    public bool HasCpuBusy { get; init; }
    public List<FrameRow> Frames { get; init; } = new();
    public string Header { get; init; } = "";
    public int DroppedGeneratedFrames { get; init; }
}

public sealed record Targets(double AvgMin, double P1Min)
{
    /// <summary>Visuals: locked 60. Balanced: steady 90 (1% low ≥ 75). Performance: ≥ 90% of the monitor's max Hz (1% low ≥ 75% of Hz).
    /// Balanced/Visuals are clamped for slow monitors so the target stays reachable on the display.</summary>
    public static Targets For(OptimizeMode mode, double hz) => mode switch
    {
        OptimizeMode.Visuals => new Targets(60.0, 55.0),
        OptimizeMode.Balanced => BalancedFor(hz),
        _ => new Targets(0.90 * hz, 0.75 * hz),
    };

    private static Targets BalancedFor(double hz)
    {
        double avg = Math.Min(90.0, 0.90 * hz);
        return new Targets(avg, Math.Round(avg * 75.0 / 90.0));
    }

    /// <summary>FPS cap written to the game config when a session succeeds (null = leave the user's cap alone).</summary>
    public static int? CapFor(OptimizeMode mode, double hz) => mode switch
    {
        OptimizeMode.Visuals => 60,
        OptimizeMode.Balanced => hz >= 100 ? 90 : null,
        _ => null,
    };

    public static string Name(OptimizeMode mode) => mode switch
    {
        OptimizeMode.Visuals => "Visuals (locked 60)",
        OptimizeMode.Balanced => "Balanced (steady 90)",
        _ => "Performance",
    };
}

public sealed record RunSummary
{
    public int Frames { get; init; }
    public double DurationSec { get; init; }
    public double MeanMs { get; init; }
    public double GpuMs { get; init; }
    public double CpuMs { get; init; }
    public double P99Ms { get; init; }
    public double P999Ms { get; init; }
    public double AvgFps { get; init; }
    public double P1Fps { get; init; }
    public double P01Fps { get; init; }
    public double GpuRatio { get; init; }
    public double CpuRatio { get; init; }
    public double FrameTimeCv { get; init; }
    public bool Hitchy { get; init; }
    public bool Capped { get; init; }
    public bool HasGpuBusy { get; init; }
    public double PotentialAvgFps { get; init; }
    public double PotentialP1Fps { get; init; }
    public Diagnosis Diagnosis { get; init; }

    public double EffAvg => Capped ? PotentialAvgFps : AvgFps;
    public double EffP1 => Capped ? PotentialP1Fps : P1Fps;
}
