# Connect an AI agent (MCP)

GameBench includes a small server for AI agents that speak the [Model Context Protocol](https://modelcontextprotocol.io) (MCP). The agent can then read your recordings and help you work out what to change.

## What it can do

| Tool | What the agent gets |
|---|---|
| `list_recordings` | Your recordings, newest first: game, time, length, average FPS, 1% low, stutters per minute, what limited the frame rate, your note |
| `get_recording` | The full summary of one recording, the same as `summary.json` |
| `compare_recordings` | Two runs side by side: FPS, 1% low, stutters, limiter, hardware use, the settings and PC changes, and what to be careful about |
| `get_settings` | The game's graphics settings captured for a recording, and the file they came from |
| `get_timeline` | FPS, worst frame time and hardware use over time, in at most 200 points |
| `get_stutters` | The longest stutters and what was measured during each |

Ask it things like "Did my last change help?" or "When does this game stutter?".

## What it cannot do

- It is **read-only**. It cannot change, delete or add recordings, or change game or Windows settings.
- It cannot record, press your hotkey or start a game. It does not start PresentMon and never asks for administrator approval.
- It cannot see why a stutter happened. The limiter is an estimate.
- It cannot promise a frame rate gain. Change one thing, record again, and compare.

## Privacy

The server talks only to the program that starts it, over that program's standard input and output. It opens no network port and needs no account, and GameBench itself sends nothing anywhere.

**The AI app you connect receives what it asks for**: numbers, game and program names (including busy background programs in hardware readings), your PC's parts and Windows details, graphics settings, and your notes. If that app uses an online service, the data goes there under that service's terms.

## Set-up

The agent's app starts the server itself with this command. GameBench does not have to be running.

```text
"C:\Program Files\GameBench\GameBench.exe" --mcp
```

For the portable zip, use the path of your own `GameBench.exe`. **Settings > AI agents > Copy setup** copies a ready configuration with the right path.

### Claude Code

In a terminal:

```powershell
claude mcp add --transport stdio --scope user gamebench -- "C:\Program Files\GameBench\GameBench.exe" --mcp
```

`--scope user` makes it available in all your projects. If PowerShell drops the `--` and the command complains about `--mcp`, write it as `'--'`. Check with `claude mcp list`. ([Claude Code MCP documentation](https://code.claude.com/docs/en/mcp))

### Claude Desktop

Open **Settings > Developer > Edit Config**. That opens `claude_desktop_config.json` (normally in `%APPDATA%\Claude`). Add the `gamebench` entry, save, then quit Claude Desktop completely and open it again.

```json
{
  "mcpServers": {
    "gamebench": {
      "command": "C:\\Program Files\\GameBench\\GameBench.exe",
      "args": ["--mcp"]
    }
  }
}
```

If the file already has an `mcpServers` section, add only the `gamebench` part inside it. ([MCP documentation for local servers](https://modelcontextprotocol.io/docs/develop/connect-local-servers))

### Other apps

Any MCP client that starts local (stdio) servers works. Give it the command `C:\Program Files\GameBench\GameBench.exe` with the single argument `--mcp`. Many accept the JSON shown above.

## Notes

- The server reads `%LOCALAPPDATA%\GameBench\recordings`, or the `recordings` folder in `GAMEBENCH_DATA` if that variable is set.
- A recording still in progress appears once it is saved.
- For an old recording without a summary, the server works the numbers out from the frames. That can take a few seconds for a long one.
- Before you uninstall GameBench, close AI apps that use it, so its files are not in use.
