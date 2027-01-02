# Changelog

All notable changes to GameHitch are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added

- A settings table for Unreal Engine 4/5 and 3 games: what each known setting usually loads, rough performance and visual cost, and the source for each entry. The figures are rules of thumb, not measurements of your PC.
- A **Limit** tab in the report shows why GameHitch names a limit (graphics card busy time and use, processor use and the busiest core, video memory, time at each limit) and lists the captured settings that would ease it, biggest likely gain first. The AI agent tool `get_settings` carries the same evidence and tags.
- Timed test mode with a second global shortcut (**Ctrl+Shift+F10**, changeable in Settings) and selectable lengths of 30, 60 (default) or 120 seconds.
- 5 second countdown notice before recording starts, sounds at the start and end, and a live countdown (or elapsed time for manual recordings when the notice stays up).
- Pressing either shortcut during the countdown cancels; pressing either during the run keeps the data and marks it **incomplete**.
- After-test notice showing average FPS, 1% low, stutter count and, when an earlier completed test of the same game and length exists, the difference from it without claiming causation.
- Live overlay with three levels (**Off**, **Simple**, **Full**), replacing the **Timer on notice** switch. Full adds FPS, 1% low over the last 10 seconds, frame time, the likely limit and, during a timed test, the difference from the last completed test at the same point in the run. Each recording stores the level and Compare says when two runs differ.
- Target frame rate on the report's **Limit** tab: pick a frame rate for an estimate of which changes would reach it at the least visual cost, or why GameHitch cannot say. It says "if the processor keeps up" whenever processor headroom is unknown, and never counts on more than 60% less time from all settings together. Pairs of timed tests that differ in one setting, at the same overlay level, correct that setting's figure for the game on this PC: blended half and half until there are three pairs.
- The report's **Next** advice, Compare and the copied report name the same setting as the Limit tab, and suggest lowering nothing for a mixed, unknown or capped limit.
- Groundwork for changing a setting an AI app suggests: one value at a time, off by default, only with the player's approval and while the game is closed, with backup and undo. Nothing in the app or the MCP server uses it yet.
- Target FPS calculation (no screen yet): from a recording and the game's known settings, an estimate of which changes reach a chosen frame rate at the least visual cost, or why it cannot say. Pairs of timed tests that differ in one setting replace that setting's estimate for the game on this PC.
- Change a game setting an AI app suggests, off by default (**Settings > Change game settings**). The new MCP tool `propose_setting_change` only saves a suggestion; a **Changes** page shows the old and new value and the file, and writes it only when you click **Apply**, with the game closed. It keeps a copy of the file, offers **Undo** (which also restores the file if it has gone missing) and, after the next recording, says whether the game kept the value. Any program running from the game's install folder counts as the game being open.
- The MCP server is no longer entirely read-only: it can save that one suggestion in GameHitch's own folder. `get_settings` lists what can be suggested.
- Recordings, summaries, `index.json`, `report.md`, lists and MCP tools now label timed tests (with length, completed/incomplete state and whether the timer was shown). Compare suggests the previous completed test of the same game and length and warns when lengths differ or a run is incomplete.

## [0.2.0] - 2026-12-27

### Changed

- Compare two runs in one scrolling report with pinned Before and After selectors, signed differences and the full list of recorded settings.
- Zoom both runs together, inspect individual stutters and compare hardware charts on matching scales. Missing readings are marked "Not read" instead of counting as zero.
- Redesigned the website and all four guides, with an interactive frame-time example and sample reports.

## [0.1.0] - 2026-12-26

First public release. (Development builds were called GameBench; their recordings and settings are moved across on first start.)

### Added

- Record a game's frame timing with one hotkey, without injecting into or hooking the game.
- Report with average FPS, 1% low, stutters, what is likely holding the frame rate back, and one thing to try next, plus hardware and stutter charts.
- Compare two recordings side by side.
- Read game graphics settings and show what changed between recordings.
- Copy a report for an AI assistant, or connect one through a local, read-only MCP server.
- Tray icon, on-screen recording notice, and dark and light themes.
- Windows installer and portable zip, with SHA-256 checksums.

### Known limitations

- The build is not code-signed, so Windows SmartScreen may warn about it.
- No CPU temperature or CPU power readings.
