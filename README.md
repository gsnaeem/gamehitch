# GameBench

GameBench records how smoothly a game runs, with one hotkey, and explains in plain words what is holding the frame rate back.

![GameBench report for one recording: average FPS, 1% low, stutters, what is holding the frame rate back, and an FPS-over-time chart. The numbers are made-up sample data.](docs/images/report-dark-1280x800.png)

## Install

1. Download `GameBench-Setup-<version>.exe` and `SHA256SUMS.txt` from the Releases page, and check the download as described in [docs/INSTALL.md](docs/INSTALL.md#checking-the-download).
2. Run the installer. Windows asks for administrator approval **once**, to install GameBench in `C:\Program Files`.
3. The installer adds your Windows account to the local group **Performance Log Users**. That lets GameBench read frame timing without asking for approval every time. **Sign out of Windows and back in once** for this to take effect. Until then, GameBench asks for approval when it records.

The build is not code-signed yet, so Windows SmartScreen may say "Windows protected your PC". Select **More info**, then **Run anyway**, but only after the checksum matches `SHA256SUMS.txt`.

[docs/INSTALL.md](docs/INSTALL.md) covers upgrades, uninstalling, the portable zip (no installer) and where files are kept.

## How to use it

1. Open GameBench and wait for **Ready to record** on the Home page. GameBench can stay in the tray while you play.
2. Start your game however you like. GameBench does not launch games.
3. In the scene you want to measure, press **Ctrl+Shift+F9**. You hear a sound and a small notice appears in a corner of the screen. Press it again to stop. The report is then ready in GameBench. You can change the hotkey in Settings. A recording stops by itself after 2 hours unless you stop it sooner.
4. Open **Recordings** and pick a recording to read its report. The buttons at the top compare it or copy it for an AI assistant; **More** renames it, saves it as an image, shows its files or deletes it.
5. To compare two settings, change one setting, record the same kind of play again, then open **Compare** and choose the two recordings.

**Games with strict anti-cheat** (Battlefield 6, for example): start GameBench and wait for **Ready to record** *before* you start the game. Some anti-cheat systems stop Windows from starting a frame-timing session once the game is running. If the game opened before GameBench was ready, GameBench shows a message saying so.

## What you get

- **The report.** The top of every report says what held the frame rate back (graphics card, processor, a frame-rate limit, or unclear) and how sure GameBench is, with the average FPS, the 1% low (the frame rate over the slowest 1% of the time) and the number of stutters. Below it are five tabs:
  - **Overview:** frame rate over time, how busy your PC was, and one thing to try next.
  - **Smoothness:** frame times, the list of stutters, any one of them drawn frame by frame, and how long frames took.
  - **Hardware:** graphics card and processor use, graphics card temperature, clock speed and power, video memory and memory over time.
  - **Game settings:** the settings at the time where GameBench could read them, and what changed since your last recording of the game.
  - **Notes and trim:** your notes, what was left out of the numbers, and trimming menus or loading screens off the ends.

  Drag across a chart to zoom. Zooming changes only what the charts show; trimming changes the numbers.
- **Compare.** One page with the two recordings side by side (the older run is **Before**): the change in FPS and stutters with any cautions, both runs' numbers next to real frame strips on the same time scale, frame rate over time in real minutes, what changed in the game's settings (first few, with **Show all** to expand the rest in place), and PC use and stutters before and after. For example: [docs/images/compare-light-1280x800.png](docs/images/compare-light-1280x800.png) (made-up sample data).
- **Copy for AI.** Copies the report as text, ready to paste into a chat assistant.
- **Save as image.** A PNG card with the game, the numbers, the verdict and your PC parts.
- **AI agents.** Connect Claude Code, Codex CLI, Gemini CLI, Cursor or Claude Desktop from **Settings > AI agents** (with **Copy setup** for other apps). They read and compare your recordings through a local, read-only MCP server. See [docs/MCP.md](docs/MCP.md).
- **Files.** Each recording is a folder in `%LOCALAPPDATA%\GameBench\recordings\`, named by its start time:

  | File | What it is |
  |---|---|
  | `summary.json` | Headline numbers, verdict and unknowns. Read this first. |
  | `report.md` | The same report as short text, with suggested next tests |
  | `timeline.csv` | One row per second |
  | `telemetry.csv` | Hardware readings about once a second while recording |
  | `capture.csv` | Every presented frame from PresentMon. Large. |
  | `settings.json` | The game's graphics settings, read when recording started, when it stopped, and after the game closed |
  | `recording.json` | GameBench's own metadata |

  The `recordings` folder also holds `README.md`, which explains every file, unit and definition, and `index.json`, which lists the recordings. AI agents can read these files directly. Not every recording has every file.

## Anti-cheat and privacy

GameBench reads frame timing from Windows' own event tracing (ETW), through Intel **PresentMon** 2.6.0, which is bundled with it and runs as a separate program.

- GameBench does not inject code into a game or hook it. It does not change game files, and it installs no driver.
- The "Recording" and "Saved" notice is an ordinary small window of GameBench's own (clicks pass through it and it never takes focus). It is not drawn by the game. In Settings you can set it to **Off**, **Briefly** (default, about a second and a half), or **While recording** (stays up until you stop, which may slightly affect frame pacing on some games).
- GameBench reads the game's settings files, read-only, when a recording starts, when it stops, and after the game closes. It keeps the graphics values.
- To know where games keep their settings, GameBench downloads a public list from GitHub about once a week: the [Ludusavi Manifest](https://github.com/mtkennerly/ludusavi-manifest). Your games are looked up in it on your PC. The request says nothing about you or your games, though GitHub sees your IP address, as with any download. You can turn this off in Settings, under Advanced, which also deletes the downloaded copy.
- No anti-cheat company has reviewed or approved GameBench, and we have not verified how PresentMon behaves alongside anti-cheat software. Do not treat GameBench as guaranteed safe. If you are unsure whether a game's anti-cheat allows it, check with the game's publisher before you use it.
- **Recordings stay on your PC.** GameBench has no account and no usage tracking, and it does not send your recordings, your settings or anything about you or your games anywhere. A recording holds frame times, hardware readings, and the names (not the paths) of the busiest running programs. If you paste a report into an AI assistant, or [connect one](docs/MCP.md), that is your choice, and what it reads then goes where that assistant sends it.

## Limits

- Windows 10 version 1809 or later, or Windows 11. 64-bit only.
- GameBench measures the frames a game presents. It cannot see inside the game, and it cannot see what caused a stutter. The report labels each stutter with what was measured during it, not a cause.
- The "what is holding it back" answer is an estimate from how busy the graphics card was. The report gives its confidence.
- Hardware readings: NVIDIA graphics cards report temperature, clock speeds and power through the NVIDIA driver. Other graphics cards report usage and memory from Windows performance counters. **There is no CPU temperature or CPU power reading.**
- GameBench cannot find or read every game's settings. It tries its own rules first, then the downloaded list. If neither works, **Find my settings** (in the report) can look for the file while you change a setting in the game, or you can pick the file yourself. You can always write your settings in the Notes box.
- Settings GameBench has no name for are shown as written in the game's file. Battlefield 6, for example, saves most quality levels as numbers.
- Some games save their settings only when they close, and some keep them online or in a form GameBench cannot read. "No saved change" does not prove that nothing changed. The reading after the game closes needs GameBench to be still running.
- Settings reading is new and has been tested with few real games so far.
- The installer is not code-signed yet. See [Install](#install).

## If something goes wrong

- **Settings > Check what's wrong** makes a short test recording of every app, says in plain words whether frames arrived, and gathers a report with the recent log. **Copy report** copies it to paste when you ask for help; your Windows user name and personal paths are taken out. It needs the recording permission to run the test, and it does not run while you are recording.
- `GameBench.exe --selfcheck report.txt` writes a similar report from a command line: the hardware, the games found, and whether the hotkey can be registered.
- If recording still asks for approval after you sign out and back in, run `GameBench.exe --diagnose-capture report.txt` from an **administrator** terminal and send the report.
- Recordings and settings are in `%LOCALAPPDATA%\GameBench`. Uninstalling keeps them unless you choose to delete them.

## Build from source

You need Windows 10 or 11 (64-bit) and the .NET SDK version pinned in [global.json](global.json) (10.0.404). From the repository root, in PowerShell:

```powershell
dotnet restore GameBench.slnx
dotnet build GameBench.slnx --configuration Release --no-restore
dotnet test tests/GameBench.Tests/GameBench.Tests.csproj --configuration Release --no-build
```

To build the release files:

```powershell
powershell -ExecutionPolicy Bypass -File build\package.ps1
```

This writes `dist\` with a self-contained `dist\app\GameBench.exe`, the portable zip, and `SHA256SUMS.txt`. It also builds the installer if Inno Setup 6 is installed. Add `-SkipTests` to skip the tests. The version number comes from `<Version>` in [Directory.Build.props](Directory.Build.props).

[CONTRIBUTING.md](CONTRIBUTING.md) has more on building, testing and reporting bugs.

## Layout

```
src/GameBench.Core       frames to analysis: timelines, limiter, hitches, summary files. Reads only the profile files; no devices.
src/GameBench.Platform   PresentMon reader, recorder, recording store, game discovery, settings readers, elevated capture helper
src/GameBench.App        WPF app: Home, Recordings, Report, Compare, Settings
tests/GameBench.Tests    xUnit tests (they use a throwaway data folder, never your own)
profiles/                game settings profiles (JSON; schema in schemas/)
tools/PresentMon/        bundled PresentMon 2.6.0 and its licence
build/                   package.ps1, the installer script and its helpers
docs/                    INSTALL.md, the UI design guide (design/), and old design notes (history/)
```

## Credits and licences

- **Intel PresentMon 2.6.0.** Copyright (C) 2017-2024 Intel Corporation. Released under the MIT licence. The licence is in [tools/PresentMon/LICENSE.txt](tools/PresentMon/LICENSE.txt) and is shipped with the app.
- **Model Context Protocol C# SDK** (`ModelContextProtocol.Core` 2.5.0). Apache-2.0, with some earlier contributions under MIT. The licence is in [third-party/ModelContextProtocol-LICENSE.txt](third-party/ModelContextProtocol-LICENSE.txt) and is shipped with the app.
- **Ludusavi Manifest.** Copyright (c) Matthew T. Kennerly. MIT licence. Its data is compiled mainly from [PCGamingWiki](https://www.pcgamingwiki.com), whose content is under CC BY-NC-SA 3.0. GameBench downloads it on your PC. It is not part of this repository or the installer.
- **Licence:** to be decided before the public release.
