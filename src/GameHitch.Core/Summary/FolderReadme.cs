namespace GameHitch.Core.Summary;

/// <summary>The static README for the recordings folder, so a person or an AI agent can read the files without guessing.</summary>
public static class FolderReadme
{
    public static readonly string Text = """
        # GameHitch recordings

        One folder per recording, named by its start time.

        | File | Contents |
        |---|---|
        | summary.json | Headline numbers, verdict and unknowns (schemaVersion 1, at most 8 KB). Read this first. |
        | report.md | The same, as short text with suggested next tests. |
        | timeline.csv | One row per second. |
        | recording.json | GameHitch's own metadata. |
        | telemetry.csv | Hardware readings about once a second while recording: GPU, CPU, memory, busiest programs. |
        | settings.json | The game's graphics settings as read from its own files (read only, filtered), when recording started, stopped and after the game closed. |
        | capture.csv | Raw PresentMon 2.x output, one row per presented frame. Large. |

        `index.json` in this folder lists all recordings, newest first. Not every recording has every file.

        ## Units
        Times (`from`, `to`, `t`, `second`) are seconds from the start of the recording. `*Ms` and `*_ms` are milliseconds.
        `*Pct` and `*_pct` are percent (0-100). `vramMb` is MB, `ramGb` is GB, `hz` is the display refresh rate.
        `null` or an empty cell means not captured: do not guess it. `missing` lists what is unknown.

        `t` in telemetry.csv is seconds since recording was started, which can differ from the frame times by about a second.
        `*_c` is degrees Celsius, `*_w` watts, `*_mb` MB. `cpu_pct` and programs in `top_processes` are percent of the
        whole CPU; `core_pct` lists each logical processor. Programs are recorded by name only.

        ## Definitions
        - Average FPS: 1000 / mean frame time of the analysed frames.
        - 1% low: 1000 / 99th-percentile frame time (nearest rank). It is not the average of the slowest 1% of frames.
        - 0.1% low: 1000 / 99.9th-percentile frame time.
        - GPU busy: share of frame time the GPU was working on the game. GPU wait: idle gaps inside the GPU's work.
        - CPU busy: time the game's CPU side spent on a frame, including waits inside the game. It is not CPU load.
        - Limiter verdict (`gpu`, `cpu`, `cap`, `mixed`, `unknown`): from GPU busy. 90% or more means GPU-limited, less
          means the GPU was waiting for work. `cap` means the frame rate was held by a frame limiter or V-Sync. This
          includes a limit that some frames missed: many frames at one shortest frame time while the CPU side waited
          and the GPU had time to spare. Confidence is then lower.
          It describes average FPS, not hitches.
        - `limiter.shares`: percent of analysed time, judged second by second.
        - Hitch: a frame at least 2.5 times the median frame time and at least 8 ms above it; slow frames under 0.25 s
          apart count once. `msLost` is the time all such frames took beyond the median. Labels state what was
          measured, not the cause.
        - Excluded: startup, loading stalls and focus loss, left out when the recording has not been trimmed by hand.
          `timeline.csv` still has those seconds, with `excluded` = 1.
        - `presentation.cap.potentialFps`: an estimate from GPU busy time of what the GPU could do without the cap.
          It was not measured.
        - `presentation.cap.settingFps`: the frame limit switched on in the game's settings file. `setting` says whether
          the measured frame rate `matches` it, `exceeded` it (so it was not active) or it was `not seen`.
        - `settings`: read from the game's settings file when recording started (`settingsSource`). Values marked `(raw)`
          are the file's numbers; their in-game names are not known. They are listed in order of likely effect on
          performance. A setting held by two files is listed once, from the game's main file (else the newest one);
          `settingsSource.differingFiles` names other files that held different values. settings.json keeps every file.
        - `changedSincePrevious`: compared with the recording of the same game before this one. `outcome` says what could
          be concluded; "no saved change found" does not prove nothing changed, because some games only save when they
          close. `asWritten` values are exactly what the game's file says. Added fields like this one do not change
          `schemaVersion`; it changes only when existing fields change meaning.
        - `telemetry`: min/avg/max over the analysed part. `gpuThrottlePct` is the share of readings in which the NVIDIA
          driver named each reason for holding clocks back (`idle` is normal when waiting for work).
        - `testSeconds`, `testCompleted`, `timerShown`: set for timed tests (30, 60 or 120 seconds). `testSeconds` and
          `testCompleted` are `null` for manual recordings; `timerShown` records whether the on-screen timer was shown.
        - `overlayLevel`: the live overlay over the game while recording, `off`, `simple` (dot and time) or `full` (live
          numbers too). Two runs with different levels may differ because of the overlay itself.
        """.ReplaceLineEndings("\n");
}
