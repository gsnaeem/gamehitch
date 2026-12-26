# GameHitch

[![CI](https://github.com/gsnaeem/gamehitch/actions/workflows/ci.yml/badge.svg)](https://github.com/gsnaeem/gamehitch/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/gsnaeem/gamehitch)](https://github.com/gsnaeem/gamehitch/releases/latest)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-blue.svg)](LICENSE)

**Find out why your game stutters.** GameHitch is a free, open-source FPS and stutter analyzer for Windows games. One hotkey records frame times, and a plain-language report says what is holding the frame rate back. It looks up where games keep their settings in a public database, and connects to AI agents through MCP. For Windows 10 (1809 or later) and Windows 11, 64-bit.

**[Download the latest release](https://github.com/gsnaeem/gamehitch/releases/latest)**

![GameHitch report for one recording: average FPS, 1% low, stutters, what is holding the frame rate back, and an FPS-over-time chart. The numbers are made-up sample data.](docs/images/report-dark-1280x800.png)

## Features

- **One hotkey.** Press **Ctrl+Shift+F9** to start and stop. No injection, no hooks, no driver.
- **A readable report.** Average FPS, 1% low, stutters, what is likely holding the frame rate back, and one thing to try next.
- **Compare two runs.** See what a settings change did to frame rate and stutters.
- **Game settings tracking.** See which graphics settings changed between recordings, where GameHitch can read them.
- **AI ready.** Copy a report for a chat assistant, or connect one through a local, read-only [MCP server](docs/MCP.md).

## Install

1. Download `GameHitch-Setup-<version>.exe` from [Releases](https://github.com/gsnaeem/gamehitch/releases/latest) and run it.
2. **Sign out of Windows and back in once**, so GameHitch can record without asking for administrator approval each time.

The build is not code-signed yet, so Windows SmartScreen may warn you. Check the file against `SHA256SUMS.txt`, then select **More info** and **Run anyway**. See [docs/INSTALL.md](docs/INSTALL.md) for checksums, the portable zip, upgrading and uninstalling.

## Quick start

1. Open GameHitch and wait for **Ready to record**.
2. Start your game.
3. Press **Ctrl+Shift+F9** in the scene you want to measure, and again to stop.
4. Open **Recordings** to read the report.

For games with strict anti-cheat, have GameHitch ready *before* you start the game. The [user guide](docs/GUIDE.md) covers the rest.

## Anti-cheat and privacy

- GameHitch reads frame timing from Windows event tracing with Intel PresentMon, running as a separate program. It does not inject into or hook a game, change game files or install a driver.
- **No anti-cheat company has reviewed or approved GameHitch.** Do not treat it as guaranteed safe; if unsure, ask the game's publisher.
- Recordings stay on your PC. There is no account or usage tracking. The only network request is a weekly download of a public [list of game settings locations](https://github.com/mtkennerly/ludusavi-manifest), which you can turn off.

[Full details](docs/GUIDE.md#anti-cheat-and-privacy) and [limits](docs/GUIDE.md#limits).

## If something goes wrong

Use **Settings > Check what's wrong**, then **Copy report**, and [open an issue](https://github.com/gsnaeem/gamehitch/issues/new/choose). More in the [user guide](docs/GUIDE.md#if-something-goes-wrong).

## Contributing

Bug reports and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) to build and test, [CHANGELOG.md](CHANGELOG.md) for what changed, and [SECURITY.md](SECURITY.md) to report a security problem.

## Licence

GameHitch is released under the [MIT licence](LICENSE). It bundles [Intel PresentMon](tools/PresentMon/LICENSE.txt) 2.6.0 (MIT) and uses the [Model Context Protocol C# SDK](third-party/ModelContextProtocol-LICENSE.txt) (Apache-2.0 and MIT). The settings location list it downloads is from the [Ludusavi Manifest](https://github.com/mtkennerly/ludusavi-manifest) (MIT), compiled mainly from [PCGamingWiki](https://www.pcgamingwiki.com) (CC BY-NC-SA 3.0); it is not part of this repository or the installer.
