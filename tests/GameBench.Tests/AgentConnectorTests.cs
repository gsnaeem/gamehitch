using System.IO;
using System.Text;
using System.Text.Json;
using GameBench.App;

namespace GameBench.Tests;

/// <summary>
/// Tests for connecting GameBench's MCP server to AI coding agents.
/// Every folder, config file, and CLI executable here is a throwaway temp path; real agent configs are never touched.
/// </summary>
public sealed class AgentConnectorTests : TempDirTest
{
    private const string SpaceUnicodeExe = @"C:\Spiele\Café 日本語\GameBench.exe";
    private const string OtherExe = @"D:\Portable\Old GameBench\GameBench.exe";
    private const string Secret = "sk-super-secret-value-must-never-leak-12345";

    private string Profile => Path.Combine(Dir, "profile");
    private string AppData => Path.Combine(Dir, "appdata");
    private string Bin => Path.Combine(Dir, "bin");

    private AgentRoots Roots(bool withBin = false, string? claudeConfigDir = null, string? codexHome = null) => new()
    {
        UserProfile = Profile,
        AppData = AppData,
        PathEnv = withBin ? Bin : "",
        ClaudeConfigDir = claudeConfigDir,
        CodexHome = codexHome,
    };

    private sealed class FakeRunner(Func<string, IReadOnlyList<string>, TimeSpan, ProcessOutcome> handler) : IProcessRunner
    {
        public List<(string Exe, string[] Args, TimeSpan Timeout)> Calls { get; } = new();

        public Task<ProcessOutcome> RunAsync(string executable, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancel = default)
        {
            Calls.Add((executable, args.ToArray(), timeout));
            return Task.FromResult(handler(executable, args, timeout));
        }
    }

    private string MakeDir(params string[] parts)
    {
        var p = Path.Combine(parts);
        Directory.CreateDirectory(p);
        return p;
    }

    private void PutFakeExe(string name)
    {
        MakeDir(Bin);
        File.WriteAllText(Path.Combine(Bin, name), "");
    }

    private AgentConnector Connector(IProcessRunner? runner = null, AgentRoots? roots = null, string exe = SpaceUnicodeExe, TimeSpan? timeout = null) =>
        new(roots ?? Roots(), runner ?? new FakeRunner((_, _, _) => new ProcessOutcome(0, false)), exe, timeout ?? TimeSpan.FromSeconds(5));

    [Fact]
    public void DetectsOnlyInstalledAgentsAndNeverCreatesConfigsForMissingOnes()
    {
        MakeDir(Profile);
        MakeDir(AppData);
        var c = Connector();
        Assert.Empty(c.Detect());
        Assert.False(File.Exists(Path.Combine(Profile, ".claude.json")));
        Assert.False(Directory.Exists(Path.Combine(Profile, ".codex")));
        Assert.False(Directory.Exists(Path.Combine(Profile, ".gemini")));
        Assert.False(Directory.Exists(Path.Combine(Profile, ".cursor")));
        Assert.False(Directory.Exists(Path.Combine(AppData, "Claude")));

        // Installing only Cursor and Claude Desktop detects only those two.
        MakeDir(Profile, ".cursor");
        MakeDir(AppData, "Claude");
        var found = c.Detect();
        Assert.Equal(new[] { AgentId.Cursor, AgentId.ClaudeDesktop }, found.Select(a => a.Id));
        Assert.All(found, a => Assert.Equal(AgentState.NotConnected, a.State));
    }

    [Fact]
    public async Task RefusesToCreateConfigForUninstalledAgent()
    {
        MakeDir(Profile);
        MakeDir(AppData);
        var result = await Connector().ConnectAsync(AgentId.Cursor);
        Assert.False(result.Ok);
        Assert.False(Directory.Exists(Path.Combine(Profile, ".cursor")));
        Assert.False(File.Exists(Path.Combine(Profile, ".cursor", "mcp.json")));
    }

    [Fact]
    public async Task ConnectsAndDisconnectsFromMissingAndEmptyJsonFiles()
    {
        var cursorDir = MakeDir(Profile, ".cursor");
        var cfg = Path.Combine(cursorDir, "mcp.json");
        var c = Connector();

        // Missing file
        var r1 = await c.ConnectAsync(AgentId.Cursor);
        Assert.True(r1.Ok, r1.Message);
        Assert.Equal(AgentState.Connected, r1.Agent.State);
        Assert.False(File.Exists(cfg + ConfigFileIO.BackupSuffix)); // nothing existed before
        using (var doc = JsonDocument.Parse(File.ReadAllText(cfg)))
        {
            var gb = doc.RootElement.GetProperty("mcpServers").GetProperty("gamebench");
            Assert.Equal(SpaceUnicodeExe, gb.GetProperty("command").GetString());
            Assert.Equal(new[] { "--mcp" }, gb.GetProperty("args").EnumerateArray().Select(x => x.GetString()!).ToArray());
        }

        // Empty whitespace file
        File.WriteAllText(cfg, "   \r\n  ");
        var r2 = await c.ConnectAsync(AgentId.Cursor);
        Assert.True(r2.Ok, r2.Message);
        Assert.Equal(AgentState.Connected, r2.Agent.State);
        Assert.True(File.Exists(cfg + ConfigFileIO.BackupSuffix));

        // Disconnect removes only gamebench entry
        var r3 = await c.DisconnectAsync(AgentId.Cursor);
        Assert.True(r3.Ok, r3.Message);
        Assert.Equal(AgentState.NotConnected, r3.Agent.State);
        using var after = JsonDocument.Parse(File.ReadAllText(cfg));
        Assert.Empty(after.RootElement.GetProperty("mcpServers").EnumerateObject());
    }

    [Fact]
    public async Task PreservesCommentsOtherSettingsOtherServersAndCreatesBackup()
    {
        var geminiDir = MakeDir(Profile, ".gemini");
        var cfg = Path.Combine(geminiDir, "settings.json");
        var original = "{\n" +
                       "  // User theme and API key\n" +
                       "  \"theme\": \"dark\",\n" +
                       $"  \"apiKey\": \"{Secret}\",\n" +
                       "  /* Existing MCP servers */\n" +
                       "  \"mcpServers\": {\n" +
                       "    \"alpha\": {\n" +
                       "      \"command\": \"npx\",\n" +
                       "      \"args\": [\"-y\", \"alpha-mcp\"] // keep inline comment\n" +
                       "    },\n" +
                       "  },\n" +
                       "}\n";
        File.WriteAllText(cfg, original, new UTF8Encoding(false));

        var c = Connector();
        var connect = await c.ConnectAsync(AgentId.GeminiCli);
        Assert.True(connect.Ok, connect.Message);
        Assert.Equal(original, File.ReadAllText(cfg + ConfigFileIO.BackupSuffix));

        var afterConnect = File.ReadAllText(cfg);
        Assert.Contains("// User theme and API key", afterConnect);
        Assert.Contains("/* Existing MCP servers */", afterConnect);
        Assert.Contains("// keep inline comment", afterConnect);
        Assert.Contains(Secret, afterConnect);
        Assert.Contains("\"alpha\"", afterConnect);
        Assert.Contains(SpaceUnicodeExe.Replace("\\", "\\\\"), afterConnect);

        // Connecting twice is idempotent and keeps everything intact
        var connectAgain = await c.ConnectAsync(AgentId.GeminiCli);
        Assert.True(connectAgain.Ok, connectAgain.Message);
        Assert.Equal(AgentState.Connected, connectAgain.Agent.State);
        Assert.Equal(afterConnect, File.ReadAllText(cfg));

        // Disconnect removes only gamebench, keeping alpha, secrets, and comments
        var disconnect = await c.DisconnectAsync(AgentId.GeminiCli);
        Assert.True(disconnect.Ok, disconnect.Message);
        Assert.Equal(AgentState.NotConnected, disconnect.Agent.State);
        var afterDisconnect = File.ReadAllText(cfg);
        Assert.Contains("// User theme and API key", afterDisconnect);
        Assert.Contains("/* Existing MCP servers */", afterDisconnect);
        Assert.Contains("// keep inline comment", afterDisconnect);
        Assert.Contains(Secret, afterDisconnect);
        Assert.Contains("\"alpha\"", afterDisconnect);
        Assert.DoesNotContain("\"gamebench\"", afterDisconnect);
    }

    [Fact]
    public async Task PreservesJsonWithoutMcpServersSectionAndTrailingLineComment()
    {
        MakeDir(Profile, ".claude");
        var cfg = Path.Combine(Profile, ".claude.json");
        var original = "{\r\n  \"theme\": \"dark\" // keep me\r\n}\r\n";
        File.WriteAllText(cfg, original, new UTF8Encoding(false));

        var c = Connector();
        var r = await c.ConnectAsync(AgentId.ClaudeCode);
        Assert.True(r.Ok, r.Message);
        var updated = File.ReadAllText(cfg);
        Assert.Contains("\"theme\": \"dark\", // keep me", updated);
        Assert.Contains("\r\n", updated);
        Assert.Equal(AgentState.Connected, c.Detect().Single().State);
    }

    [Fact]
    public async Task PreservesEncodingBomAndLineEndings()
    {
        var claudeDesktop = MakeDir(AppData, "Claude");
        var cfg = Path.Combine(claudeDesktop, "claude_desktop_config.json");

        foreach (var enc in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true), new UnicodeEncoding(false, true) })
        {
            var original = "{\r\n  \"other\": true\r\n}\r\n";
            File.WriteAllBytes(cfg, ConfigFileIO.Encode(enc, original));

            var r = await Connector().ConnectAsync(AgentId.ClaudeDesktop);
            Assert.True(r.Ok, r.Message);
            var bytes = File.ReadAllBytes(cfg);
            var expectedPreamble = enc.GetPreamble();
            Assert.Equal(expectedPreamble, bytes.Take(expectedPreamble.Length).ToArray());
            var (decodedEnc, decodedText) = ConfigFileIO.Decode(bytes);
            Assert.Equal(expectedPreamble, decodedEnc.GetPreamble());
            Assert.Contains("\r\n", decodedText);
            Assert.Contains(SpaceUnicodeExe.Replace("\\", "\\\\"), decodedText);
        }
    }

    [Fact]
    public async Task DetectsOtherCopyAndUpdatesWithoutDroppingExtraKeys()
    {
        var cursorDir = MakeDir(Profile, ".cursor");
        var cfg = Path.Combine(cursorDir, "mcp.json");
        File.WriteAllText(cfg, $$"""
        {
          "mcpServers": {
            "other": { "command": "node", "args": ["index.js"] },
            "gamebench": {
              "type": "stdio",
              "command": "{{OtherExe.Replace("\\", "\\\\")}}",
              "args": ["--mcp"],
              "env": { "FOO": "bar" }
            }
          }
        }
        """);

        var c = Connector();
        var info = Assert.Single(c.Detect());
        Assert.Equal(AgentState.ConnectedOtherCopy, info.State);

        var upd = await c.UpdateAsync(AgentId.Cursor);
        Assert.True(upd.Ok, upd.Message);
        Assert.Equal(AgentState.Connected, upd.Agent.State);

        using var doc = JsonDocument.Parse(File.ReadAllText(cfg));
        var gb = doc.RootElement.GetProperty("mcpServers").GetProperty("gamebench");
        Assert.Equal(SpaceUnicodeExe, gb.GetProperty("command").GetString());
        Assert.Equal("stdio", gb.GetProperty("type").GetString());
        Assert.Equal("bar", gb.GetProperty("env").GetProperty("FOO").GetString());
        Assert.Equal("node", doc.RootElement.GetProperty("mcpServers").GetProperty("other").GetProperty("command").GetString());
    }

    [Fact]
    public async Task RefusesToOverwriteOrRemoveNonGameBenchServerNamedGamebench()
    {
        var cursorDir = MakeDir(Profile, ".cursor");
        var cfg = Path.Combine(cursorDir, "mcp.json");
        var original = """
        {
          "mcpServers": {
            "gamebench": { "command": "node", "args": ["custom.js"] }
          }
        }
        """;
        File.WriteAllText(cfg, original);

        var c = Connector();
        Assert.Equal(AgentState.Conflict, Assert.Single(c.Detect()).State);
        Assert.False((await c.ConnectAsync(AgentId.Cursor)).Ok);
        Assert.False((await c.UpdateAsync(AgentId.Cursor)).Ok);
        Assert.False((await c.DisconnectAsync(AgentId.Cursor)).Ok);
        Assert.Equal(original, File.ReadAllText(cfg));
    }

    [Fact]
    public async Task RefusesDamagedJsonAndNeverLeaksSecrets()
    {
        var cursorDir = MakeDir(Profile, ".cursor");
        var cfg = Path.Combine(cursorDir, "mcp.json");
        var damaged = $"{{ \"token\": \"{Secret}\", ";
        File.WriteAllText(cfg, damaged);

        var c = Connector();
        var info = Assert.Single(c.Detect());
        Assert.Equal(AgentState.ConfigError, info.State);
        Assert.DoesNotContain(Secret, info.Message ?? "");

        var r = await c.ConnectAsync(AgentId.Cursor);
        Assert.False(r.Ok);
        Assert.DoesNotContain(Secret, r.Message);
        Assert.Equal(damaged, File.ReadAllText(cfg));
    }

    [Fact]
    public async Task RefusesReadOnlyConfigFile()
    {
        var cursorDir = MakeDir(Profile, ".cursor");
        var cfg = Path.Combine(cursorDir, "mcp.json");
        var original = "{\n  \"mcpServers\": {}\n}\n";
        File.WriteAllText(cfg, original);
        File.SetAttributes(cfg, FileAttributes.ReadOnly);
        try
        {
            var r = await Connector().ConnectAsync(AgentId.Cursor);
            Assert.False(r.Ok);
            Assert.Contains("read-only", r.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(original, File.ReadAllText(cfg));
        }
        finally
        {
            File.SetAttributes(cfg, FileAttributes.Normal);
        }
    }

    [Fact]
    public void RefusesWriteWhenFileChangedInTheMeantime()
    {
        var cursorDir = MakeDir(Profile, ".cursor");
        var cfg = Path.Combine(cursorDir, "mcp.json");
        File.WriteAllText(cfg, "{ \"a\": 1 }");
        var snap = ConfigFileIO.Read(cfg);
        File.WriteAllText(cfg, "{ \"a\": 2 }");
        var ex = Assert.Throws<ConfigFileIO.ConfigFileException>(() => ConfigFileIO.WriteAtomic(snap, "{ \"a\": 3 }", false));
        Assert.Contains("changed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("{ \"a\": 2 }", File.ReadAllText(cfg));
    }

    [Fact]
    public async Task CodexTomlConnectUpdateDisconnectPreservesCommentsAndTables()
    {
        var codexDir = MakeDir(Profile, ".codex");
        var cfg = Path.Combine(codexDir, "config.toml");
        var original = "# Codex settings\n" +
                       "model = \"gpt-5\"\n" +
                       $"token = \"{Secret}\"\n\n" +
                       "[mcp_servers.other]\n" +
                       "command = \"npx\" # keep inline\n" +
                       "args = [\"-y\", \"other-mcp\"]\n\n" +
                       "# Section header comment\n" +
                       "[features]\n" +
                       "enabled = true\n";
        File.WriteAllText(cfg, original, new UTF8Encoding(false));

        var c = Connector();
        Assert.Equal(AgentState.NotConnected, Assert.Single(c.Detect()).State);

        var r1 = await c.ConnectAsync(AgentId.CodexCli);
        Assert.True(r1.Ok, r1.Message);
        Assert.Equal(AgentState.Connected, r1.Agent.State);
        Assert.Equal(original, File.ReadAllText(cfg + ConfigFileIO.BackupSuffix));

        var afterConnect = File.ReadAllText(cfg);
        Assert.Contains("# Codex settings", afterConnect);
        Assert.Contains(Secret, afterConnect);
        Assert.Contains("[mcp_servers.other]", afterConnect);
        Assert.Contains("# keep inline", afterConnect);
        Assert.Contains("# Section header comment", afterConnect);
        Assert.Contains("[mcp_servers.gamebench]", afterConnect);
        Assert.Contains(TomlConfigEditor.EscapeTomlBasicString(SpaceUnicodeExe), afterConnect);

        // Connect twice is idempotent
        var r2 = await c.ConnectAsync(AgentId.CodexCli);
        Assert.True(r2.Ok, r2.Message);
        Assert.Equal(afterConnect, File.ReadAllText(cfg));

        // Detect other copy and update
        var otherToml = original + $"\n[mcp_servers.gamebench]\ncommand = {TomlConfigEditor.EscapeTomlBasicString(OtherExe)} # old\nargs = [\"--mcp\"]\n";
        File.WriteAllText(cfg, otherToml);
        Assert.Equal(AgentState.ConnectedOtherCopy, Assert.Single(c.Detect()).State);
        var upd = await c.UpdateAsync(AgentId.CodexCli);
        Assert.True(upd.Ok, upd.Message);
        Assert.Contains("# old", File.ReadAllText(cfg));
        Assert.Contains(TomlConfigEditor.EscapeTomlBasicString(SpaceUnicodeExe), File.ReadAllText(cfg));

        // Disconnect removes only gamebench section
        var disc = await c.DisconnectAsync(AgentId.CodexCli);
        Assert.True(disc.Ok, disc.Message);
        Assert.Equal(AgentState.NotConnected, disc.Agent.State);
        var afterDisc = File.ReadAllText(cfg);
        Assert.DoesNotContain("[mcp_servers.gamebench]", afterDisc);
        Assert.Contains("[mcp_servers.other]", afterDisc);
        Assert.Contains("[features]", afterDisc);
        Assert.Contains(Secret, afterDisc);
    }

    [Fact]
    public async Task CodexTomlRefusesDamagedFileAndNonGameBenchEntry()
    {
        var codexDir = MakeDir(Profile, ".codex");
        var cfg = Path.Combine(codexDir, "config.toml");

        File.WriteAllText(cfg, $"secret = \"{Secret}\"\n[mcp_servers.broken\n");
        var info = Assert.Single(Connector().Detect());
        Assert.Equal(AgentState.ConfigError, info.State);
        Assert.DoesNotContain(Secret, info.Message ?? "");
        Assert.False((await Connector().ConnectAsync(AgentId.CodexCli)).Ok);

        var conflict = "[mcp_servers.gamebench]\nurl = \"https://example.com/mcp\"\n";
        File.WriteAllText(cfg, conflict);
        Assert.Equal(AgentState.Conflict, Assert.Single(Connector().Detect()).State);
        Assert.False((await Connector().DisconnectAsync(AgentId.CodexCli)).Ok);
        Assert.Equal(conflict, File.ReadAllText(cfg));
    }

    [Fact]
    public async Task UsesDocumentedCliArgsWhenNativeExeIsOnPathAndIgnoresCmdShims()
    {
        MakeDir(Profile);
        PutFakeExe("claude.exe");
        PutFakeExe("codex.exe");
        PutFakeExe("gemini.cmd"); // .cmd shim must be ignored to avoid cmd.exe
        MakeDir(Profile, ".gemini");

        var cfgClaude = Path.Combine(Profile, ".claude.json");
        var cfgCodex = Path.Combine(Profile, ".codex", "config.toml");

        var runner = new FakeRunner((exe, args, _) =>
        {
            var name = Path.GetFileName(exe);
            if (name == "claude.exe" && args.Contains("add"))
                File.WriteAllText(cfgClaude, JsonConfigEditor.Connect("", SpaceUnicodeExe, "\n"));
            else if (name == "claude.exe" && args.Contains("remove"))
                File.WriteAllText(cfgClaude, "{\n  \"mcpServers\": {}\n}\n");
            else if (name == "codex.exe" && args.Contains("add"))
            {
                MakeDir(Profile, ".codex");
                File.WriteAllText(cfgCodex, TomlConfigEditor.Connect("", SpaceUnicodeExe, "\n"));
            }
            return new ProcessOutcome(0, false);
        });

        var c = Connector(runner, Roots(withBin: true));
        var found = c.Detect();
        Assert.Equal(new[] { AgentId.ClaudeCode, AgentId.CodexCli, AgentId.GeminiCli }, found.Select(a => a.Id));
        Assert.True(found.Single(a => a.Id == AgentId.ClaudeCode).UsesCli);
        Assert.True(found.Single(a => a.Id == AgentId.CodexCli).UsesCli);
        Assert.False(found.Single(a => a.Id == AgentId.GeminiCli).UsesCli);

        var rClaude = await c.ConnectAsync(AgentId.ClaudeCode);
        Assert.True(rClaude.Ok, rClaude.Message);
        Assert.Equal(new[] { "mcp", "add", "--transport", "stdio", "--scope", "user", "gamebench", "--", SpaceUnicodeExe, "--mcp" }, runner.Calls[0].Args);

        var rCodex = await c.ConnectAsync(AgentId.CodexCli);
        Assert.True(rCodex.Ok, rCodex.Message);
        Assert.Equal(new[] { "mcp", "add", "gamebench", "--", SpaceUnicodeExe, "--mcp" }, runner.Calls[1].Args);

        var rGemini = await c.ConnectAsync(AgentId.GeminiCli);
        Assert.True(rGemini.Ok, rGemini.Message);
        Assert.Equal(2, runner.Calls.Count); // edited settings.json directly, never called gemini.cmd

        var rDisc = await c.DisconnectAsync(AgentId.ClaudeCode);
        Assert.True(rDisc.Ok, rDisc.Message);
        Assert.Equal(new[] { "mcp", "remove", "--scope", "user", "gamebench" }, runner.Calls[2].Args);
    }

    [Fact]
    public async Task HandlesCliFailureTimeoutAndRestoresBackupOnPartialUpdate()
    {
        MakeDir(Profile);
        PutFakeExe("claude.exe");
        var cfg = Path.Combine(Profile, ".claude.json");
        var oldContent = JsonConfigEditor.Connect("", OtherExe, "\n");
        File.WriteAllText(cfg, oldContent);

        // Failing CLI
        var failRunner = new FakeRunner((_, _, _) => new ProcessOutcome(1, false));
        var rFail = await Connector(failRunner, Roots(withBin: true)).UpdateAsync(AgentId.ClaudeCode);
        Assert.False(rFail.Ok);
        Assert.Equal(oldContent, File.ReadAllText(cfg));

        // Hanging (timed out) CLI
        var hangRunner = new FakeRunner((_, _, _) => new ProcessOutcome(-1, TimedOut: true));
        var rHang = await Connector(hangRunner, Roots(withBin: true)).UpdateAsync(AgentId.ClaudeCode);
        Assert.False(rHang.Ok);
        Assert.Contains("time", rHang.Message, StringComparison.OrdinalIgnoreCase);

        // Update where remove succeeds then add fails -> backup restored
        var partialRunner = new FakeRunner((_, args, _) =>
        {
            if (args.Contains("remove")) { File.WriteAllText(cfg, "{\"mcpServers\":{}}"); return new ProcessOutcome(0, false); }
            return new ProcessOutcome(1, false);
        });
        var rPartial = await Connector(partialRunner, Roots(withBin: true)).UpdateAsync(AgentId.ClaudeCode);
        Assert.False(rPartial.Ok);
        Assert.Equal(oldContent, File.ReadAllText(cfg));
    }

    [Fact]
    public async Task HonorsClaudeConfigDirAndCodexHomeOverrides()
    {
        var customClaude = MakeDir(Dir, "custom-claude");
        var customCodex = MakeDir(Dir, "custom-codex");
        var c = Connector(roots: Roots(claudeConfigDir: customClaude, codexHome: customCodex));

        var found = c.Detect();
        Assert.Equal(new[] { AgentId.ClaudeCode, AgentId.CodexCli }, found.Select(a => a.Id));
        Assert.Equal(Path.Combine(customClaude, ".claude.json"), found[0].ConfigPath);
        Assert.Equal(Path.Combine(customCodex, "config.toml"), found[1].ConfigPath);

        Assert.True((await c.ConnectAsync(AgentId.ClaudeCode)).Ok);
        Assert.True((await c.ConnectAsync(AgentId.CodexCli)).Ok);
        Assert.True(File.Exists(Path.Combine(customClaude, ".claude.json")));
        Assert.True(File.Exists(Path.Combine(customCodex, "config.toml")));
    }

    [Fact]
    public async Task RealProcessRunnerKillsHangingProcessOnTimeout()
    {
        var runner = new RealProcessRunner();
        var outcome = await runner.RunAsync(
            Path.Combine(Environment.SystemDirectory, "ping.exe"),
            new[] { "-n", "30", "127.0.0.1" },
            TimeSpan.FromMilliseconds(250));
        Assert.True(outcome.TimedOut);
    }

    [Fact]
    public async Task AgentRowViewModelExposesStatesAndAutomationNames()
    {
        var info = new AgentInfo(AgentId.ClaudeCode, "Claude Code", "", AgentState.ConnectedOtherCopy, null, "Restart Claude Code to pick up the change.", true);
        var called = new List<string>();
        var row = new AgentRowViewModel(info, (r, action) => { called.Add(action); return Task.CompletedTask; });
        Assert.Equal("Connected to another copy", row.StatusText);
        Assert.False(row.CanConnect);
        Assert.True(row.CanUpdate);
        Assert.True(row.CanDisconnect);
        Assert.Equal("Update Claude Code", row.UpdateName);
        Assert.Equal("Disconnect Claude Code", row.DisconnectName);

        row.UpdateCommand.Execute(null);
        await Task.Yield();
        Assert.Equal(new[] { "update" }, called);
    }
}
