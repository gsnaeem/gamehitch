using GameBench.Platform.Recording;

namespace GameBench.App;

/// <summary>Whether GameBench may record right now, and if not, why.</summary>
public enum PermissionState { CanRecord, NeedsPrompt, PendingSignOut, Declined, HelperStopped, AntiCheatFirst }

public sealed record PermissionFacts
{
    public RecorderState Recorder { get; init; }
    /// <summary>Elevated, or a signed-in member of Performance Log Users: no prompt needed.</summary>
    public bool Direct { get; init; }
    /// <summary>Added to Performance Log Users, but Windows applies that only after signing out.</summary>
    public bool PendingSignOut { get; init; }
    public bool Declined { get; init; }
    public bool HelperStopped { get; init; }
    public bool AntiCheatBlocked { get; init; }
}

public static class PermissionRules
{
    public static PermissionState Resolve(PermissionFacts f)
    {
        if (f.AntiCheatBlocked) return PermissionState.AntiCheatFirst;
        if (f.Recorder is not (RecorderState.NotArmed or RecorderState.Arming)) return PermissionState.CanRecord;
        if (f.Declined) return PermissionState.Declined;
        if (f.HelperStopped) return PermissionState.HelperStopped;
        if (f.Direct) return PermissionState.CanRecord;
        return f.PendingSignOut ? PermissionState.PendingSignOut : PermissionState.NeedsPrompt;
    }

    /// <summary>
    /// Whether to get ready by itself at launch. Without a prompt, always. With one, only when the user has just opened the
    /// window on purpose, has been through the first run, asked for it, and no full screen game is in front.
    /// </summary>
    public static bool ShouldPrepareOnLaunch(bool direct, bool background, bool firstRunDone, bool askOnStartup, bool fullScreenGame) =>
        direct || (!background && firstRunDone && askOnStartup && !fullScreenGame);
}
