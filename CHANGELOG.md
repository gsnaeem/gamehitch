# Changelog

All notable changes to GameHitch are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/).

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
