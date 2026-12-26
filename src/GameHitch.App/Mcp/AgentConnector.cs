using System.Diagnostics;
using System.IO;

namespace GameHitch.App;

public enum AgentId { ClaudeCode, CodexCli, GeminiCli, Cursor, ClaudeDesktop }

public enum AgentState
{
    NotConnected,
    Connected,
    ConnectedOtherCopy,
    Conflict,
    ConfigError,
}

public sealed record AgentRoots
{
    public required string UserProfile { get; init; }
    public required string AppData { get; init; }
    public string? PathEnv { get; init; }
    public string? ClaudeConfigDir { get; init; }
    public string? CodexHome { get; init; }

    public static AgentRoots Real() => new()
    {
        UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        PathEnv = Environment.GetEnvironmentVariable("PATH"),
        ClaudeConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
        CodexHome = Environment.GetEnvironmentVariable("CODEX_HOME"),
    };

    public static AgentRoots Empty() => new() { UserProfile = "", AppData = "", PathEnv = "" };
}

public sealed record ProcessOutcome(int ExitCode, bool TimedOut, string? Error = null);

public interface IProcessRunner
{
    Task<ProcessOutcome> RunAsync(string executable, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancel = default);
}

/// <summary>Runs a native executable directly with ArgumentList (never a shell string), with timeout and discarded output.</summary>
public sealed class RealProcessRunner : IProcessRunner
{
    public async Task<ProcessOutcome> RunAsync(string executable, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancel = default)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                return new ProcessOutcome(-1, false, "Could not start the agent command.");

            // Drain and discard output so the child never blocks on a full pipe and config secrets are never kept or logged.
            var drainOut = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancel);
            var drainErr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancel);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token);
                // a program the command left running may hold the pipes open; the command itself has finished
                try { await Task.WhenAll(drainOut, drainErr).WaitAsync(TimeSpan.FromSeconds(1)); } catch (TimeoutException) { }
                return new ProcessOutcome(process.ExitCode, false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return new ProcessOutcome(-1, TimedOut: !cancel.IsCancellationRequested);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new ProcessOutcome(-1, false, "Could not run the agent command.");
        }
    }
}

public sealed record AgentInfo(
    AgentId Id,
    string Name,
    string ConfigPath,
    AgentState State,
    string? Message,
    string RestartNote,
    bool UsesCli);

public sealed record AgentActionResult(bool Ok, AgentInfo Agent, string Message);

public interface IAgentConnector
{
    IReadOnlyList<AgentInfo> Detect();
    Task<AgentActionResult> ConnectAsync(AgentId id, CancellationToken cancel = default);
    Task<AgentActionResult> UpdateAsync(AgentId id, CancellationToken cancel = default);
    Task<AgentActionResult> DisconnectAsync(AgentId id, CancellationToken cancel = default);
}

/// <summary>
/// Detects installed AI agents, reads their user-scope MCP config state, and connects, updates, or disconnects GameHitch.
/// Prefers the agent's own CLI executable (.exe) when installed on PATH; otherwise edits the documented config file safely.
/// Never reads or creates files for agents that aren't installed, never logs file contents, and never uses a shell string.
/// </summary>
public sealed class AgentConnector : IAgentConnector
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private readonly AgentRoots _roots;
    private readonly IProcessRunner _runner;
    private readonly string _exe;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private sealed record AgentSpec(
        AgentId Id,
        string Name,
        bool IsToml,
        string? CliName,
        string RestartNote,
        Func<AgentRoots, (string ConfigPath, string[] DetectDirs)> Locate,
        Func<string, IReadOnlyList<string>>? BuildAddArgs,
        Func<IReadOnlyList<string>>? BuildRemoveArgs);

    private static readonly AgentSpec[] Specs =
    {
        new(
            AgentId.ClaudeCode,
            "Claude Code",
            IsToml: false,
            CliName: "claude",
            RestartNote: "Restart Claude Code to pick up the change.",
            Locate: r =>
            {
                var configDir = ValidRooted(r.ClaudeConfigDir);
                var cfg = configDir is not null
                    ? Path.Combine(configDir, ".claude.json")
                    : Path.Combine(r.UserProfile, ".claude.json");
                var dirs = configDir is not null
                    ? new[] { configDir }
                    : new[] { Path.Combine(r.UserProfile, ".claude") };
                return (cfg, dirs);
            },
            BuildAddArgs: exe => new[] { "mcp", "add", "--transport", "stdio", "--scope", "user", JsonConfigEditor.ServerName, "--", exe, McpHost.Argument },
            BuildRemoveArgs: () => new[] { "mcp", "remove", "--scope", "user", JsonConfigEditor.ServerName }),

        new(
            AgentId.CodexCli,
            "Codex CLI",
            IsToml: true,
            CliName: "codex",
            RestartNote: "Restart Codex to pick up the change.",
            Locate: r =>
            {
                var home = ValidRooted(r.CodexHome) ?? Path.Combine(r.UserProfile, ".codex");
                return (Path.Combine(home, "config.toml"), new[] { home });
            },
            BuildAddArgs: exe => new[] { "mcp", "add", JsonConfigEditor.ServerName, "--", exe, McpHost.Argument },
            BuildRemoveArgs: () => new[] { "mcp", "remove", JsonConfigEditor.ServerName }),

        new(
            AgentId.GeminiCli,
            "Gemini CLI",
            IsToml: false,
            CliName: "gemini",
            RestartNote: "Restart Gemini CLI to pick up the change.",
            Locate: r =>
            {
                var dir = Path.Combine(r.UserProfile, ".gemini");
                return (Path.Combine(dir, "settings.json"), new[] { dir });
            },
            // Separate "--" so Gemini CLI does not parse "--mcp" as its own flag.
            BuildAddArgs: exe => new[] { "mcp", "add", "--scope", "user", "--transport", "stdio", JsonConfigEditor.ServerName, exe, "--", McpHost.Argument },
            BuildRemoveArgs: () => new[] { "mcp", "remove", "--scope", "user", JsonConfigEditor.ServerName }),

        new(
            AgentId.Cursor,
            "Cursor",
            IsToml: false,
            CliName: null,
            RestartNote: "Restart Cursor to pick up the change.",
            Locate: r =>
            {
                var dir = Path.Combine(r.UserProfile, ".cursor");
                return (Path.Combine(dir, "mcp.json"), new[] { dir });
            },
            BuildAddArgs: null,
            BuildRemoveArgs: null),

        new(
            AgentId.ClaudeDesktop,
            "Claude Desktop",
            IsToml: false,
            CliName: null,
            RestartNote: "Quit Claude Desktop completely and open it again.",
            Locate: r =>
            {
                var dir = Path.Combine(r.AppData, "Claude");
                return (Path.Combine(dir, "claude_desktop_config.json"), new[] { dir });
            },
            BuildAddArgs: null,
            BuildRemoveArgs: null),
    };

    public AgentConnector(AgentRoots roots, IProcessRunner runner, string currentExe, TimeSpan? timeout = null)
    {
        _roots = roots;
        _runner = runner;
        _exe = currentExe;
        _timeout = timeout ?? DefaultTimeout;
    }

    public static string CurrentExecutable() =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "GameHitch.exe");

    public IReadOnlyList<AgentInfo> Detect()
    {
        var list = new List<AgentInfo>();
        foreach (var spec in Specs)
        {
            if (TryDetect(spec) is { } info)
                list.Add(info);
        }
        return list;
    }

    public Task<AgentActionResult> ConnectAsync(AgentId id, CancellationToken cancel = default) =>
        ChangeAsync(id, ActionKind.Connect, cancel);

    public Task<AgentActionResult> UpdateAsync(AgentId id, CancellationToken cancel = default) =>
        ChangeAsync(id, ActionKind.Update, cancel);

    public Task<AgentActionResult> DisconnectAsync(AgentId id, CancellationToken cancel = default) =>
        ChangeAsync(id, ActionKind.Disconnect, cancel);

    private enum ActionKind { Connect, Update, Disconnect }

    private async Task<AgentActionResult> ChangeAsync(AgentId id, ActionKind kind, CancellationToken cancel)
    {
        var spec = Specs.First(s => s.Id == id);
        await _gate.WaitAsync(cancel);
        try
        {
            var detected = TryDetect(spec);
            if (detected is null)
            {
                var missing = new AgentInfo(spec.Id, spec.Name, "", AgentState.ConfigError, $"{spec.Name} wasn't found on this PC.", spec.RestartNote, false);
                return new AgentActionResult(false, missing, $"{spec.Name} wasn't found on this PC.");
            }

            string? cli = FindCliExe(spec.CliName);
            ConfigFileIO.Snapshot before;
            try { before = ConfigFileIO.Read(detected.ConfigPath); }
            catch (ConfigFileIO.ConfigFileException ex)
            {
                var err = detected with { State = AgentState.ConfigError, Message = ex.Message };
                return new AgentActionResult(false, err, ex.Message);
            }

            if (before.Exists && before.IsReadOnly)
            {
                const string msg = "The settings file is read-only. Change its permissions and try again.";
                return new AgentActionResult(false, detected with { Message = msg }, msg);
            }

            var current = InspectSnapshot(spec, before);
            if (current.Status is EntryStatus.Conflict or EntryStatus.Error)
            {
                var msg = current.ErrorMessage ?? "GameHitch couldn't safely change that settings file.";
                var state = current.Status == EntryStatus.Conflict ? AgentState.Conflict : AgentState.ConfigError;
                return new AgentActionResult(false, detected with { State = state, Message = msg }, msg);
            }

            if (kind == ActionKind.Disconnect && current.Status == EntryStatus.Missing)
                return new AgentActionResult(true, detected with { State = AgentState.NotConnected, Message = null }, $"{spec.Name} is already disconnected.");
            if (kind == ActionKind.Connect && current.Status == EntryStatus.Connected)
                return new AgentActionResult(true, detected with { State = AgentState.Connected, Message = spec.RestartNote }, $"{spec.Name} is already connected.");

            // Prefer the agent's documented CLI executable (.exe) when installed on PATH.
            if (cli is not null && spec.BuildAddArgs is not null && spec.BuildRemoveArgs is not null)
            {
                var cliResult = await RunCliActionAsync(spec, cli, detected, before, kind, cancel);
                if (cliResult is not null) return cliResult;
            }

            // Otherwise edit the documented user-scope config file safely (backup, temp file, atomic replace).
            return EditFileAction(spec, detected, before, kind);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AgentActionResult?> RunCliActionAsync(
        AgentSpec spec,
        string cliExe,
        AgentInfo detected,
        ConfigFileIO.Snapshot before,
        ActionKind kind,
        CancellationToken cancel)
    {
        string? backup = null;
        try { backup = ConfigFileIO.BackupExisting(before.Path); }
        catch (ConfigFileIO.ConfigFileException ex)
        {
            return new AgentActionResult(false, detected with { Message = ex.Message }, ex.Message);
        }

        if (kind == ActionKind.Update)
        {
            var rem = await _runner.RunAsync(cliExe, spec.BuildRemoveArgs!(), _timeout, cancel);
            if (rem.TimedOut)
                return FailCli(detected, $"{spec.Name} didn't finish in time. Try again, or use Copy setup.");
            if (rem.ExitCode != 0)
                return FailCli(detected, $"{spec.Name} couldn't update its settings. Try again, or use Copy setup.");

            var add = await _runner.RunAsync(cliExe, spec.BuildAddArgs!(_exe), _timeout, cancel);
            if (add.TimedOut || add.ExitCode != 0)
            {
                if (backup is not null) ConfigFileIO.RestoreBackup(backup, before.Path);
                var msg = add.TimedOut
                    ? $"{spec.Name} didn't finish in time. Your previous settings were kept."
                    : $"{spec.Name} couldn't update its settings. Your previous settings were kept.";
                return FailCli(Refresh(spec, detected) with { Message = msg }, msg);
            }
        }
        else if (kind == ActionKind.Connect)
        {
            var add = await _runner.RunAsync(cliExe, spec.BuildAddArgs!(_exe), _timeout, cancel);
            if (add.TimedOut)
                return FailCli(detected, $"{spec.Name} didn't finish in time. Try again, or use Copy setup.");
            if (add.ExitCode != 0)
                return FailCli(detected, $"{spec.Name} couldn't update its settings. Try again, or use Copy setup.");
        }
        else
        {
            var rem = await _runner.RunAsync(cliExe, spec.BuildRemoveArgs!(), _timeout, cancel);
            if (rem.TimedOut)
                return FailCli(detected, $"{spec.Name} didn't finish in time. Try again, or use Copy setup.");
            if (rem.ExitCode != 0)
                return FailCli(detected, $"{spec.Name} couldn't remove GameHitch. Try again, or use Copy setup.");
        }

        var after = Refresh(spec, detected);
        var wanted = kind == ActionKind.Disconnect ? AgentState.NotConnected : AgentState.Connected;
        if (after.State != wanted)
        {
            var msg = $"{spec.Name} ran, but its settings file didn't show the expected change. Use Copy setup to check it.";
            return new AgentActionResult(false, after with { Message = msg }, msg);
        }

        var okMsg = kind switch
        {
            ActionKind.Connect => $"Connected to {spec.Name}. {spec.RestartNote}",
            ActionKind.Update => $"Updated {spec.Name}. {spec.RestartNote}",
            _ => $"Disconnected from {spec.Name}. {spec.RestartNote}",
        };
        return new AgentActionResult(true, after with { Message = spec.RestartNote }, okMsg);
    }

    private static AgentActionResult FailCli(AgentInfo info, string message) =>
        new(false, info with { Message = message }, message);

    private AgentActionResult EditFileAction(AgentSpec spec, AgentInfo detected, ConfigFileIO.Snapshot before, ActionKind kind)
    {
        try
        {
            string updated = kind == ActionKind.Disconnect
                ? (spec.IsToml ? TomlConfigEditor.Disconnect(before.Text, _exe) : JsonConfigEditor.Disconnect(before.Text, _exe))
                : (spec.IsToml ? TomlConfigEditor.Connect(before.Text, _exe, before.NewLine) : JsonConfigEditor.Connect(before.Text, _exe, before.NewLine));

            // Only create the parent directory for an already-detected agent (e.g. CLI found even before first config write).
            ConfigFileIO.WriteAtomic(before, updated, createParentDirectory: true);

            var after = Refresh(spec, detected);
            var msg = kind switch
            {
                ActionKind.Connect => $"Connected to {spec.Name}. {spec.RestartNote}",
                ActionKind.Update => $"Updated {spec.Name}. {spec.RestartNote}",
                _ => $"Disconnected from {spec.Name}. {spec.RestartNote}",
            };
            return new AgentActionResult(true, after with { Message = spec.RestartNote }, msg);
        }
        catch (ConfigFileIO.ConfigFileException ex)
        {
            var after = Refresh(spec, detected);
            return new AgentActionResult(false, after with { Message = ex.Message }, ex.Message);
        }
    }

    private AgentInfo Refresh(AgentSpec spec, AgentInfo fallback) => TryDetect(spec) ?? fallback;

    private AgentInfo? TryDetect(AgentSpec spec)
    {
        if (string.IsNullOrWhiteSpace(_roots.UserProfile) && string.IsNullOrWhiteSpace(_roots.AppData))
            return null;

        var (configPath, detectDirs) = spec.Locate(_roots);
        bool hasProfile = spec.Id == AgentId.ClaudeDesktop
            ? !string.IsNullOrWhiteSpace(_roots.AppData)
            : !string.IsNullOrWhiteSpace(_roots.UserProfile);
        if (!hasProfile) return null;

        string? cli = FindCliExe(spec.CliName);
        bool configExists = File.Exists(configPath);
        bool dirExists = detectDirs.Any(Directory.Exists);
        if (cli is null && !configExists && !dirExists)
            return null;

        // Cursor and Claude Desktop require their own directory or config file to exist (no CLI).
        if (spec.CliName is null && !configExists && !dirExists)
            return null;

        try
        {
            var snap = ConfigFileIO.Read(configPath);
            var entry = InspectSnapshot(spec, snap);
            var state = MapState(entry.Status);
            return new AgentInfo(spec.Id, spec.Name, configPath, state, entry.ErrorMessage, spec.RestartNote, cli is not null);
        }
        catch (ConfigFileIO.ConfigFileException ex)
        {
            return new AgentInfo(spec.Id, spec.Name, configPath, AgentState.ConfigError, ex.Message, spec.RestartNote, cli is not null);
        }
    }

    private EntryReadResult InspectSnapshot(AgentSpec spec, ConfigFileIO.Snapshot snap)
    {
        if (!snap.Exists || string.IsNullOrWhiteSpace(snap.Text))
            return new EntryReadResult(EntryStatus.Missing);
        return spec.IsToml
            ? TomlConfigEditor.Inspect(snap.Text, _exe)
            : JsonConfigEditor.Inspect(snap.Text, _exe);
    }

    private static AgentState MapState(EntryStatus status) => status switch
    {
        EntryStatus.Connected => AgentState.Connected,
        EntryStatus.ConnectedOtherCopy => AgentState.ConnectedOtherCopy,
        EntryStatus.Conflict => AgentState.Conflict,
        EntryStatus.Error => AgentState.ConfigError,
        _ => AgentState.NotConnected,
    };

    private static string? ValidRooted(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path) ? path : null;

    /// <summary>Looks up a native <c>.exe</c> only (never <c>.cmd</c>/<c>.bat</c> shims) to avoid invoking cmd.exe.</summary>
    private string? FindCliExe(string? cliName)
    {
        if (string.IsNullOrEmpty(cliName) || string.IsNullOrWhiteSpace(_roots.PathEnv)) return null;
        var exeName = cliName + ".exe";
        foreach (var raw in _roots.PathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(raw.Trim('"'), exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* skip malformed PATH entries */ }
        }
        return null;
    }
}
