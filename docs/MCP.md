# Connect an AI agent (MCP)

GameHitch includes a small server for AI agents that speak the [Model Context Protocol](https://modelcontextprotocol.io) (MCP). The agent can then read your recordings, help you work out what to change and, if you allow it, suggest one setting change for you to apply.

## What it can do

| Tool | What the agent gets |
|---|---|
| `list_recordings` | Your recordings, newest first: game, time, length, whether it is a timed test (and completed or incomplete), average FPS, 1% low, stutters per minute, what limited the frame rate, your note |
| `get_recording` | The full summary of one recording, the same as `summary.json` (including `testSeconds`, `testCompleted`, `timerShown` and `overlayLevel`) |
| `compare_recordings` | Two runs side by side: FPS, 1% low, stutters, limiter, hardware use, the settings and PC changes, and what to be careful about (including incomplete tests or differing test lengths). With `before: "previous"`, a timed test picks the previous completed test of the same game and length when one exists. |
| `get_settings` | The game's graphics settings captured for a recording, the file they came from, timed test metadata, the limit with the numbers behind it, what known settings usually affect and cost, and which would ease the limit |
| `get_timeline` | FPS, worst frame time and hardware use over time, in at most 200 points |
| `get_stutters` | The longest stutters and what was measured during each |
| `propose_setting_change` | Saves one suggested setting change for you to apply or dismiss in GameHitch. It writes no game file |

Ask it things like "Did my last change help?" or "When does this game stutter?".

### Limit and setting tags in `get_settings`

| Field | Meaning |
|---|---|
| `limit` | `verdict`, `confidence`, `why`, `evidence` (the numbers as short lines) and `advice` |
| `limit.wouldEase` | Settings that would ease this limit and are not already at their cheapest, biggest likely gain first: `name`, `current`, and `try` (one step lower). Left out for a frame cap, a mixed or unknown limit, or when there is nothing to list |
| `settingTags` | Every captured setting GameHitch knows about: `name`, `current`, `affects` (`graphics card`, `processor`, `video memory`), `cost` and `visualCost` (`low`, `medium`, `high`), `source` and `easesLimit` |

A setting with no tag is unknown, not free. The costs are rough ratings, not measurements. `limit` is left out when the recording's frames cannot be read; `settingTags` is left out when GameHitch knows none of the settings.

## Suggesting a setting change

Off until you turn on **Settings > Change game settings** in GameHitch. While it is off, `propose_setting_change` saves nothing.

`get_settings` lists under `changeable` what can be suggested: `section`, `key`, `file`, the current `value` and the `allowed` values. The agent passes those to `propose_setting_change`, which checks them and saves the suggestion in `%LOCALAPPDATA%\GameHitch\changes`. Only one suggestion can wait at a time, and it expires after 24 hours.

Nothing changes until you click **Apply** on GameHitch's **Changes** page, with the game closed. See [Changing a game setting](GUIDE.md#changing-a-game-setting).

## What it cannot do

- All tools but `propose_setting_change` are **read-only**. None can change, delete or add recordings, or change a game's files, a game's settings or Windows. The agent cannot apply, dismiss or undo a change, and never receives the copies of your settings files.
- This limits what the GameHitch server does. An agent that has its own access to your files is not limited by it.
- It cannot record, press your hotkey or start a game. It does not start PresentMon and never asks for administrator approval.
- It cannot see why a stutter happened. The limiter is an estimate.
- It cannot promise a frame rate gain. Change one thing, record again, and compare.

## Privacy

The server talks only to the program that starts it, over that program's standard input and output. It opens no network port and needs no account, and GameHitch itself sends nothing anywhere.

**The AI app you connect receives what it asks for**: numbers, game and program names (including busy background programs in hardware readings), your PC's parts and Windows details, graphics settings, and your notes. If that app uses an online service, the data goes there under that service's terms.

## Set-up

### One-click setup in GameHitch

Open **Settings > AI agents**. GameHitch lists the supported AI apps it finds on this PC and shows whether each one is **Not connected**, **Connected**, or **Connected to another copy** (with **Update**). Click **Connect** next to an app to add GameHitch at user scope so it works in every project, or **Disconnect** to remove only the `gamehitch` entry that GameHitch added.

Before changing a settings file, GameHitch backs it up to `<file>.gamehitch.bak` and writes through a temporary file, keeping your other settings, comments and encoding. It refuses to edit damaged, read-only or conflicting files, and it never creates a settings file for an app that is not installed. Restart the AI app after connecting or disconnecting (for Claude Desktop, quit it completely and open it again).

Supported apps:

| App | User-scope settings file | Command used when a native `.exe` is on `PATH` | Official docs |
|---|---|---|---|
| Claude Code | `%USERPROFILE%\.claude.json` (or `CLAUDE_CONFIG_DIR`) | `claude mcp add --transport stdio --scope user gamehitch -- "<exe>" --mcp` | [Claude Code MCP](https://code.claude.com/docs/en/mcp) |
| Codex CLI | `%USERPROFILE%\.codex\config.toml` (or `CODEX_HOME`) | `codex mcp add gamehitch -- "<exe>" --mcp` | [Codex MCP](https://developers.openai.com/codex/mcp) |
| Gemini CLI | `%USERPROFILE%\.gemini\settings.json` | `gemini mcp add --scope user --transport stdio gamehitch "<exe>" -- --mcp` | [Gemini CLI MCP](https://geminicli.com/docs/tools/mcp-server/) |
| Cursor | `%USERPROFILE%\.cursor\mcp.json` | Edited directly | [Cursor MCP](https://cursor.com/docs/context/mcp) |
| Claude Desktop | `%APPDATA%\Claude\claude_desktop_config.json` | Edited directly | [MCP local servers](https://modelcontextprotocol.io/docs/develop/connect-local-servers) |

If a command-line app is installed only as a `.cmd`/`.bat` wrapper, GameHitch edits its documented settings file directly instead of going through a shell.

### Manual setup

The agent's app starts the server itself with this command. GameHitch does not have to be running.

```text
"C:\Program Files\GameHitch\GameHitch.exe" --mcp
```

For the portable zip, use the path of your own `GameHitch.exe`. **Settings > AI agents > Copy setup** copies a ready configuration with the right path.

### Claude Code

In a terminal:

```powershell
claude mcp add --transport stdio --scope user gamehitch -- "C:\Program Files\GameHitch\GameHitch.exe" --mcp
```

`--scope user` makes it available in all your projects. If PowerShell drops the `--` and the command complains about `--mcp`, write it as `'--'`. Check with `claude mcp list`. ([Claude Code MCP documentation](https://code.claude.com/docs/en/mcp))

### Codex CLI

In a terminal:

```powershell
codex mcp add gamehitch -- "C:\Program Files\GameHitch\GameHitch.exe" --mcp
```

Or add this to `%USERPROFILE%\.codex\config.toml`:

```toml
[mcp_servers.gamehitch]
command = "C:\\Program Files\\GameHitch\\GameHitch.exe"
args = ["--mcp"]
```

Check with `codex mcp list`. ([Codex MCP documentation](https://developers.openai.com/codex/mcp))

### Gemini CLI

In a terminal:

```powershell
gemini mcp add --scope user --transport stdio gamehitch "C:\Program Files\GameHitch\GameHitch.exe" -- --mcp
```

Check with `gemini mcp list`. ([Gemini CLI MCP documentation](https://geminicli.com/docs/tools/mcp-server/))

### Cursor

Add the `gamehitch` entry under `mcpServers` in `%USERPROFILE%\.cursor\mcp.json`, then restart Cursor. ([Cursor MCP documentation](https://cursor.com/docs/context/mcp))

### Claude Desktop

Open **Settings > Developer > Edit Config**. That opens `claude_desktop_config.json` (normally in `%APPDATA%\Claude`). Add the `gamehitch` entry, save, then quit Claude Desktop completely and open it again.

```json
{
  "mcpServers": {
    "gamehitch": {
      "command": "C:\\Program Files\\GameHitch\\GameHitch.exe",
      "args": ["--mcp"]
    }
  }
}
```

If the file already has an `mcpServers` section, add only the `gamehitch` part inside it. ([MCP documentation for local servers](https://modelcontextprotocol.io/docs/develop/connect-local-servers))

### Other apps

Any MCP client that starts local (stdio) servers works. Give it the command `C:\Program Files\GameHitch\GameHitch.exe` with the single argument `--mcp`. Many accept the JSON shown above.

## Notes

- The server reads `%LOCALAPPDATA%\GameHitch\recordings`, or the `recordings` folder in `GAMEHITCH_DATA` if that variable is set.
- A recording still in progress appears once it is saved.
- For an old recording without a summary, the server works the numbers out from the frames. That can take a few seconds for a long one.
- Before you uninstall GameHitch, close AI apps that use it, so its files are not in use.
