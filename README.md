# GameHitch

[![CI](https://github.com/gsnaeem/gamehitch/actions/workflows/ci.yml/badge.svg)](https://github.com/gsnaeem/gamehitch/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/gsnaeem/gamehitch)](https://github.com/gsnaeem/gamehitch/releases/latest)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-blue.svg)](LICENSE)

Find out why your game stutters. GameHitch is a free, open-source Windows app that records FPS and frame times while you play, then reports the stutters and what was holding the frame rate back. It runs on 64-bit Windows 10 (1809 or later) and Windows 11.

**[Download for Windows](https://github.com/gsnaeem/gamehitch/releases/latest)** or see the [website](https://gsnaeem.github.io/gamehitch/).

![GameHitch report: 123 FPS average, 101 1% low, 39 stutters, processor with low confidence, and a frame rate chart](docs/images/report-dark-1280x800.png)

Screenshots show made-up sample data.

## What you get

- Average FPS, 1% low (the frame rate over the slowest 1% of the time) and every stutter on a timeline, with the frames around it.
- Whether the graphics card, the processor or a frame-rate limit was holding you back. This is an estimate, and the report says how confident it is.
- One thing to try next.
- A comparison of two recordings, so you can tell whether a settings change helped.
- The graphics settings that changed between recordings, for games whose settings files GameHitch can read. It cannot read every game.
- An optional [live overlay](docs/GUIDE.md#live-overlay) with FPS, 1% low, frame time and the likely limit while you record. It is off the game's process: an ordinary window on top.
- If you turn it on, an AI app can suggest [one settings change at a time](docs/GUIDE.md#changing-a-game-setting) for you to apply or dismiss.
- Graphics card, processor and memory use. NVIDIA cards also report temperature, power and clock speed. There is no CPU temperature.

![Frame time chart with each stutter marked, and the frames around an 86 ms stutter](docs/images/report-smoothness-dark-1280x800.png)

## Record your first game

1. Download `GameHitch-Setup-<version>.exe` from [Releases](https://github.com/gsnaeem/gamehitch/releases/latest) and run it. The installer is not code-signed yet, so Windows SmartScreen may warn you: check the file against `SHA256SUMS.txt`, then select **More info** and **Run anyway**.
2. Sign out of Windows and back in once, so recording does not ask for administrator approval each time.
3. Open GameHitch, wait for **Ready to record**, then start your game. With strict anti-cheat, this order matters.
4. Press **Ctrl+Shift+F9** in the part that stutters. Press it again to stop.
5. Open **Recordings** and read the report.

[INSTALL.md](docs/INSTALL.md) covers checksums, the portable zip, upgrading and uninstalling. The [user guide](docs/GUIDE.md) covers everything else.

## Guides

- [What are 1% lows?](https://gsnaeem.github.io/gamehitch/1-percent-lows/)
- [How to measure frame time in PC games](https://gsnaeem.github.io/gamehitch/measure-frame-time/)
- [Why your PC game stutters: graphics card, processor or frame cap?](https://gsnaeem.github.io/gamehitch/fix-game-stuttering/)
- [CapFrameX, MSI Afterburner, PresentMon and GameHitch compared](https://gsnaeem.github.io/gamehitch/fps-benchmark-tools-compared/)

## AI assistants

GameHitch has no AI built in. **Copy for AI** copies a report to paste into a chat assistant. You can also connect Claude Code, Codex CLI, Gemini CLI, Cursor or Claude Desktop through a local [MCP server](docs/MCP.md). It reads your recordings; the one thing it can save is a suggested setting change for you to decide on.

## Anti-cheat and privacy

- GameHitch reads frame timing from Windows event tracing with Intel PresentMon, running as a separate program. It does not inject into or hook a game or install a driver.
- Recording changes no game files. The one exception is [changing a game setting](docs/GUIDE.md#changing-a-game-setting): off by default, and GameHitch writes only when you click **Apply** or **Undo**.
- **No anti-cheat company has reviewed or approved GameHitch.** Do not treat it as guaranteed safe; if unsure, ask the game's publisher.
- Recordings stay on your PC. There is no account or usage tracking. The only network request is a weekly download of a public [list of game settings locations](https://github.com/mtkennerly/ludusavi-manifest), which you can turn off.
- If you paste a report into an AI assistant or connect one, what it reads goes wherever that assistant sends it.

[Full details](docs/GUIDE.md#anti-cheat-and-privacy) and [limits](docs/GUIDE.md#limits).

## If something goes wrong

Open **Settings > Check what's wrong**, select **Copy report** and paste it into a [new issue](https://github.com/gsnaeem/gamehitch/issues/new/choose). The [user guide](docs/GUIDE.md#if-something-goes-wrong) has more.

## Contributing

[CONTRIBUTING.md](CONTRIBUTING.md) explains how to build and test. See also the [changelog](CHANGELOG.md) and how to [report a security problem](SECURITY.md).

## Licence

[MIT](LICENSE). GameHitch bundles [Intel PresentMon](tools/PresentMon/LICENSE.txt) 2.6.0 (MIT) and uses the [Model Context Protocol C# SDK](third-party/ModelContextProtocol-LICENSE.txt) (Apache-2.0 and MIT). The settings location list it downloads is the [Ludusavi Manifest](https://github.com/mtkennerly/ludusavi-manifest) (MIT), compiled mainly from [PCGamingWiki](https://www.pcgamingwiki.com) (CC BY-NC-SA 3.0); it is not part of this repository or the installer.
