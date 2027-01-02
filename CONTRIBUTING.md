# Contributing to GameHitch

Thanks for helping. GameHitch is a Windows app: the UI is WPF, the analysis is plain C#, and the capture uses Intel
PresentMon. Read the [README](README.md) first, especially its anti-cheat and privacy section. Changes must keep those
statements true.

## Build

You need Windows 10 (1809 or later) or Windows 11, 64-bit, and the .NET SDK pinned in [global.json](global.json)
(10.0.404). Run these from the repository root in PowerShell:

```powershell
dotnet restore GameHitch.slnx
dotnet build GameHitch.slnx --configuration Release --no-restore
```

The installer needs Inno Setup 6 (`ISCC.exe`). Without it, packaging still builds the portable zip.

## Test

```powershell
dotnet test tests/GameHitch.Tests/GameHitch.Tests.csproj --configuration Release --no-build
```

The suite is xUnit. At the time of writing all of its tests pass. The tests do not start a game. They write all app
data (recordings, captures, logs) to a throwaway folder, selected by the `GAMEHITCH_DATA` environment variable, so they
never touch your own `%LOCALAPPDATA%\GameHitch`. Please run them before you open a pull request.

`DiagnosticsTests` and `CaptureHelperProtocolTests` use the real Windows trace system: they run the bundled PresentMon,
which starts real traces if your account is allowed to. No test stops a trace it did not start, but do not run these two
while GameHitch is recording, because extra traces can disturb the measurement. To leave them out, add
`--filter "FullyQualifiedName!~Diagnostics&FullyQualifiedName!~CaptureHelper"`.

Other checks:

- **Packaging:** `powershell -ExecutionPolicy Bypass -File build\package.ps1` runs the tests, publishes a
  self-contained app to `dist\app`, and writes the portable zip, `SHA256SUMS.txt` and, when Inno Setup 6 is present,
  the installer. Use `-SkipTests` to skip the tests. If the publish step fails with `MSB4166` ("child node exited
  prematurely"), run the command again; it is a transient MSBuild error.
- **Installer smoke test:** `build\installer\smoke-test.ps1` installs, upgrades and uninstalls GameHitch under
  `Program Files` and changes the recording-permission group. It refuses to run anywhere except GitHub Actions, so
  it runs in CI (`.github/workflows/release.yml`) and not on your PC.
- **UI screens:** `dist\app\GameHitch.exe --screenshot <folder>` renders the screens off-screen with made-up demo data.
  Options are `--screens`, `--theme`, `--size` and `--scale`; see [src/GameHitch.App/Demo/Screenshot.cs](src/GameHitch.App/Demo/Screenshot.cs).
  For UI work, follow [docs/design/DESIGN.md](docs/design/DESIGN.md).
  AI agents also get the `frontend-design` skill in `.claude/skills/` (from
  [anthropics/skills](https://github.com/anthropics/skills), Apache 2.0). Where the two differ, DESIGN.md wins.

## Things to keep true

- `GameHitch.Core` holds the analysis. Keep it free of device, registry and UI code.
- GameHitch's own code must not inject into or hook a game, or write to a game process. The notice shown over a game
  stays an ordinary window that ignores the mouse and never takes focus. Reading a
  game's settings files is allowed when it is read-only.
- The one write to a game's files is a settings change the player asked for. It is off by default, needs the player's
  approval for each change, and goes through `Platform/Changes/SettingChanges.cs`. The MCP server may only save a
  suggestion; it never writes a game file.
- Do not add usage tracking or uploads. The README says recordings never leave the PC. The only
  network call is the weekly download of the public settings-location list, which the user can turn off. Open an issue before adding any
  other network call.
- Do not add a driver.
- Do not commit or bundle the downloaded settings-location list. Its data has its own licence.
- Do not commit recordings, `dist\`, or anything from `%LOCALAPPDATA%\GameHitch`.

## Releasing

Every merge to `main` builds and smoke-tests the installer. To publish a release, raise `<Version>` in
[Directory.Build.props](Directory.Build.props) and add a `## [x.y.z] - date` section to [CHANGELOG.md](CHANGELOG.md)
in the same pull request. Merging it creates the tag and the GitHub release, with that section as its notes.

## Reporting a bug

1. If you can, reproduce it with a recording, and note the game and whether it has anti-cheat.
2. From the folder that contains `GameHitch.exe` (`dist\app`, or `C:\Program Files\GameHitch` for the installed copy),
   run this in a terminal:

   ```powershell
   .\GameHitch.exe --selfcheck report.txt
   ```

   It writes the hardware, displays, the games it found, whether the hotkey can be registered, and the recordings it has.
3. Also attach `session.log` from `%LOCALAPPDATA%\GameHitch\logs\` (press `Win+R` and paste that folder to open it).
4. If recording fails with "exit code 6" or "access denied", also run `.\GameHitch.exe --diagnose-capture diag.txt`
   from an **administrator** terminal and attach `diag.txt`.
5. Describe what you did, what you expected, and what happened. Include your Windows version and graphics card.

### What not to include

- **Personal details.** The self-check report and the log contain file paths, and those paths include your Windows
  user name. Replace it with `<you>` before you post. Do not post email addresses, account names, serial numbers,
  IP addresses or passwords.
- **Recordings.** Do not attach a recording folder or its `capture.csv` or `recording.json` in a public issue. If a
  maintainer needs one, ask first and send it privately.
- **Screenshots** that show personal information, such as your name, your accounts or your notifications.
- **Cheats, exploits or anti-cheat bypasses.** Describe the symptom only, for example "recording fails with exit code 6
  while game X is running".

## Licence

Contributions are released under the [MIT licence](LICENSE).
