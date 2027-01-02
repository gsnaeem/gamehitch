# GameHitch user guide

## How to use it

1. Open GameHitch and wait for **Ready to record** on the Home page. GameHitch can stay in the tray while you play.
2. Start your game however you like. GameHitch does not launch games.
3. In the scene you want to measure, press **Ctrl+Shift+F9**. You hear a sound and a small notice appears in a corner of the screen. Press it again to stop. The report is then ready in GameHitch. You can change the hotkey in Settings. A recording stops by itself after 2 hours unless you stop it sooner.
4. For a repeatable run of a fixed length, press **Ctrl+Shift+F10** (changeable in Settings). You get a 5 second countdown in the notice, then recording starts for 30, 60 (default) or 120 seconds, with a sound at the start and end. Press either shortcut during the countdown to cancel, or during the run to stop early and keep the data as **incomplete**.
5. Open **Recordings** and pick a recording to read its report. Timed tests are labelled with their length (and **incomplete** if stopped early). The buttons at the top compare it, copy it for an AI assistant or delete it.
6. To compare two settings, change one setting, record the same kind of play again, then open **Compare** and choose the two recordings. For a timed test, Compare suggests the previous completed test of the same game and length, and warns if lengths differ or a run is incomplete.

**Games with strict anti-cheat** (Battlefield 6, for example): start GameHitch and wait for **Ready to record** *before* you start the game. Some anti-cheat systems stop Windows from starting a frame-timing session once the game is running. If the game opened before GameHitch was ready, GameHitch shows a message saying so.

## Live overlay

**Settings > Live overlay** chooses what stays over the game while you record. It needs the on-screen notice to be on. It shows during timed tests, and during manual recordings when the notice is set to **While recording**.

- **Off:** no timer or numbers.
- **Simple** (default): a red dot and the time left in a timed test, or the time elapsed.
- **Full:** also shows:
  - **FPS** and **frame time** over the last second.
  - **1% low** over the last 10 seconds.
  - The likely limit (graphics card, processor or frame rate cap) and how sure GameHitch is. It uses the same rules as the report, over the last 10 seconds.
  - During a timed test, **vs last test**: how the average FPS and 1% low so far differ from your last completed test of the same game and length, at the same point in that run. Play may differ between runs, so this is not proof that a change helped.

A number GameHitch can't work out shows as a dash, and the limit and comparison lines stay empty rather than guess. The numbers change once a second. **Full** may affect frame pacing a little more than **Simple**, and GameHitch does a little more work while you play, so compare runs made with the same level. Each recording stores its level, and **Compare** says when two differ.

## Target frame rate

On the report's **Limit** tab, pick a frame rate. GameHitch shows which settings to lower, from what to what, choosing the set that changes the picture least, and what average you might get. **All of it is an estimate.** Pick **No target** to go back to the list of settings that ease the limit.

- While the graphics card is the limit, nothing shows how fast your processor can go. The plan then says **if the processor keeps up**.
- Savings of settings overlap, so a plan never counts on more than 60% less time in all, which is at most 2.5 times the frame rate.
- A frame rate cap, a mixed or unknown limit, a very short recording, or a game whose settings GameHitch does not know gets a reason instead of a plan.
- Timed tests make it better. Record two of the same length that differ in one setting, with the same overlay level. GameHitch counts half of what they measured and half of its general figure (a measurement counts as at most twice that figure) until there are three such pairs, and then uses the measurement. The play can differ between two runs, so one pair proves little.

## What you get

- **The report.** The top of every report says what held the frame rate back (graphics card, processor, a frame-rate limit, or unclear) and how sure GameHitch is, with the average FPS, the 1% low (the frame rate over the slowest 1% of the time) and the number of stutters. Below it are five tabs:
  - **Overview:** frame rate over time, how busy your PC was, and one thing to try next.
  - **Limit:** why GameHitch names that limit (how busy the graphics card was on each frame and overall, processor use and the busiest core, video memory, and the share of time at each limit), and which of the game's settings would ease it, biggest likely gain first, with what each usually affects and a rough cost. A frame rate cap gets one piece of advice instead: raise or remove it. A mixed or unknown limit gets no list. Only settings GameHitch knows about are listed, and the ratings are estimates, so change one thing and record again. Pick a **Target frame rate** on the same tab for an estimated plan (see [Target frame rate](#target-frame-rate)).
  - **Stutters:** every stutter on a timeline, the chosen one frame by frame, and what the PC was waiting on during them.
  - **Hardware:** graphics card and processor use, temperature, power, clock speed and memory on one shared timeline.
  - **Settings:** the game's settings at the time, with what changed since your last recording first, and your notes.

  Drag across a chart to zoom. Zooming changes only what the charts show; **Trim to this** makes the numbers use that part only.
- **Compare.** Pick two recordings, then scroll through **Overview**, **Stutters**, **Hardware** and **Settings** on one page. The older run starts as **Before**. **Change** shows After minus Before, with changes in usage shown in percentage points. A missing reading says **Not read**, not zero.
  - Drag across a chart to zoom both runs together. Select a stutter in either run to see its frames. The two frame strips always cover the same amount of time.
  - **What changed** previews the first few settings changes. **Settings** shows the full list, including unchanged settings, notes, the measured app and any trim. Use **Open report** to edit either recording.

  [Example comparison](images/compare-light-1280x800.png) (made-up sample data).
- **Copy for AI.** Copies the report as text, ready to paste into a chat assistant.
- **AI agents.** Connect Claude Code, Codex CLI, Gemini CLI, Cursor or Claude Desktop from **Settings > AI agents** (with **Copy setup** for other apps). They read and compare your recordings through a local MCP server, and, if you allow it, can suggest a setting change. See [docs/MCP.md](MCP.md).
- **Files.** Each recording is a folder in `%LOCALAPPDATA%\GameHitch\recordings\`, named by its start time:

  | File | What it is |
  |---|---|
  | `summary.json` | Headline numbers, verdict and unknowns. Read this first. |
  | `report.md` | The same report as short text, with suggested next tests |
  | `timeline.csv` | One row per second |
  | `telemetry.csv` | Hardware readings about once a second while recording |
  | `capture.csv` | Every presented frame from PresentMon. Large. |
  | `settings.json` | The game's graphics settings, read when recording started, when it stopped, and after the game closed |
  | `recording.json` | GameHitch's own metadata |

  The `recordings` folder also holds `README.md`, which explains every file, unit and definition, and `index.json`, which lists the recordings. AI agents can read these files directly. Not every recording has every file.

## Changing a game setting

A connected AI app can suggest a change to a game's graphics settings. This is off until you turn on **Settings > Change game settings**.

1. Ask the AI app for a change. It saves one suggestion, and no game file changes. A **Changes** page appears in GameHitch.
2. **Changes** shows the setting, the old and new value, the full path of the file, and why it can't be applied right now, if it can't.
3. Close the game, then click **Apply** or **Dismiss**. A suggestion expires after 24 hours.
4. To go back, click **Undo**. It puts only that one value back, and keeps whatever else was saved since. It works even after you turn changes off. If the settings file has gone missing, Undo puts the copy from before the change back.
5. Record the game again. After the game closes, GameHitch says whether the file still holds the new value.

What it will change:

- Only one value at a time, only for settings GameHitch knows about, only to a value it knows the setting accepts, only from one it knows (a resolution scale of 0, the game's default, is left alone), and only where the setting already appears exactly once in the file.
- Never while the game is running, and never if GameHitch can't tell. Any program running from the game's install folder counts as the game, so close its launcher and helpers too.
- Never `Engine.ini`, the registry, read-only files, or files in the install folder of a game with anti-cheat.

Before writing, GameHitch saves a copy of the whole settings file in `%LOCALAPPDATA%\GameHitch\changes`. It reads the file back after writing and restores the copy if anything else differs. If another program saved the file just then, its save is left in place, or kept in that folder before anything is put over it. If the file can't be read back, the change is listed as **not checked** and can still be undone. Copies for changes that failed or weren't checked are never cleared out. The copies are unfiltered and stay on your PC; the MCP server never reads them out.

A game may overwrite the change, or keep the setting somewhere else too. **No anti-cheat company has approved editing its files.** If you are unsure, change the setting in the game's own menu.

## Anti-cheat and privacy

GameHitch reads frame timing from Windows' own event tracing (ETW), through Intel **PresentMon** 2.6.0, which is bundled with it and runs as a separate program.

- GameHitch does not inject code into a game or hook it. It installs no driver. Recording changes no game files; the only write to one is [a change you apply or undo](#changing-a-game-setting).
- The "Recording" and "Saved" notice is an ordinary small window of GameHitch's own (clicks pass through it and it never takes focus). It is not drawn by the game. In Settings you can set it to **Off**, **Briefly** (default, about a second and a half), or **While recording** (stays up until you stop, which may slightly affect frame pacing on some games). **Live overlay** sets what that notice shows while recording: see [Live overlay](#live-overlay).
- For recordings, GameHitch reads the game's settings files, without writing to them, when a recording starts, when it stops, and after the game closes. It keeps the graphics values.
- To know where games keep their settings, GameHitch downloads a public list from GitHub about once a week: the [Ludusavi Manifest](https://github.com/mtkennerly/ludusavi-manifest). Your games are looked up in it on your PC. The request says nothing about you or your games, though GitHub sees your IP address, as with any download. You can turn this off in Settings, under Advanced, which also deletes the downloaded copy.
- No anti-cheat company has reviewed or approved GameHitch, and we have not verified how PresentMon behaves alongside anti-cheat software. Do not treat GameHitch as guaranteed safe. If you are unsure whether a game's anti-cheat allows it, check with the game's publisher before you use it.
- **Recordings stay on your PC.** GameHitch has no account and no usage tracking, and it does not send your recordings, your settings or anything about you or your games anywhere. A recording holds frame times, hardware readings, and the names (not the paths) of the busiest running programs. If you paste a report into an AI assistant, or [connect one](MCP.md), that is your choice, and what it reads then goes where that assistant sends it.

## Limits

- Windows 10 version 1809 or later, or Windows 11. 64-bit only.
- GameHitch measures the frames a game presents. It cannot see inside the game, and it cannot see what caused a stutter. The report labels each stutter with what was measured during it, not a cause.
- The "what is holding it back" answer is an estimate from how busy the graphics card was. The report gives its confidence.
- Hardware readings: NVIDIA graphics cards report temperature, clock speeds and power through the NVIDIA driver. Other graphics cards report usage and memory from Windows performance counters. **There is no CPU temperature or CPU power reading.**
- GameHitch cannot find or read every game's settings. It tries its own rules first, then the downloaded list. If neither works, **Find my settings** (in the report) can look for the file while you change a setting in the game, or you can pick the file yourself. You can always write your settings in the Notes box.
- Settings GameHitch has no name for are shown as written in the game's file. Battlefield 6, for example, saves most quality levels as numbers.
- Some games save their settings only when they close, and some keep them online or in a form GameHitch cannot read. "No saved change" does not prove that nothing changed. The reading after the game closes needs GameHitch to be still running.
- Settings reading is new and has been tested with few real games so far.
- The installer is not code-signed yet. See [Install](INSTALL.md#windows-smartscreen-warning).

## If something goes wrong

- **Settings > Check what's wrong** makes a short test recording of every app, says in plain words whether frames arrived, and gathers a report with the recent log. **Copy report** copies it to paste when you ask for help; your Windows user name and personal paths are taken out. It needs the recording permission to run the test, and it does not run while you are recording.
- `GameHitch.exe --selfcheck report.txt` writes a similar report from a command line: the hardware, the games found, and whether the hotkey can be registered.
- If recording still asks for approval after you sign out and back in, run `GameHitch.exe --diagnose-capture report.txt` from an **administrator** terminal and send the report.
- Recordings and settings are in `%LOCALAPPDATA%\GameHitch`. Uninstalling keeps them unless you choose to delete them.

## Build from source

You need Windows 10 or 11 (64-bit) and the .NET SDK version pinned in [global.json](../global.json) (10.0.404). From the repository root, in PowerShell:

```powershell
dotnet restore GameHitch.slnx
dotnet build GameHitch.slnx --configuration Release --no-restore
dotnet test tests/GameHitch.Tests/GameHitch.Tests.csproj --configuration Release --no-build
```

To build the release files:

```powershell
powershell -ExecutionPolicy Bypass -File build\package.ps1
```

This writes `dist\` with a self-contained `dist\app\GameHitch.exe`, the portable zip, and `SHA256SUMS.txt`. It also builds the installer if Inno Setup 6 is installed. Add `-SkipTests` to skip the tests. The version number comes from `<Version>` in [Directory.Build.props](../Directory.Build.props).

[CONTRIBUTING.md](../CONTRIBUTING.md) has more on building, testing and reporting bugs.

## Layout

```
src/GameHitch.Core       frames to analysis: timelines, limiter, hitches, summary files. Reads only the profile files; no devices.
src/GameHitch.Platform   PresentMon reader, recorder, recording store, game discovery, settings readers, elevated capture helper
src/GameHitch.App        WPF app: Home, Recordings, Report, Compare, Settings
tests/GameHitch.Tests    xUnit tests (they use a throwaway data folder, never your own)
profiles/                game settings profiles (JSON; schema in schemas/)
tools/PresentMon/        bundled PresentMon 2.6.0 and its licence
build/                   package.ps1, the installer script and its helpers
docs/                    install, user and MCP guides, and the UI design guide (design/)
```
