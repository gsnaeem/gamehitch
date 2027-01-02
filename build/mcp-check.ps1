# Starts "GameHitch.exe --mcp" the way an AI app does, lists its tools, asks for the recordings, closes stdin and expects
# a clean exit. It uses a throwaway data folder, so no real recording is read. Used by package.ps1 and the smoke test.
#
#   pwsh -File build\mcp-check.ps1 -Exe dist\app\GameHitch.exe
#
# Exit code 0 when everything worked. -KeepRunning returns the running server instead, for the upgrade test.
param(
    [Parameter(Mandatory)][string]$Exe,
    [switch]$KeepRunning
)

$ErrorActionPreference = 'Stop'
$data = Join-Path ([IO.Path]::GetTempPath()) ('gb-mcp-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $data | Out-Null

$psi = New-Object Diagnostics.ProcessStartInfo (Resolve-Path -LiteralPath $Exe).Path
$psi.Arguments = '--mcp'
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.EnvironmentVariables['GAMEHITCH_DATA'] = $data
foreach ($v in 'DOTNET_ROOT', 'DOTNET_ROOT(x86)', 'DOTNET_MULTILEVEL_LOOKUP') { $psi.EnvironmentVariables.Remove($v) }

$server = [Diagnostics.Process]::Start($psi)
$errors = $server.StandardError.ReadToEndAsync()

function Send([string]$message) { $server.StandardInput.Write($message + "`n"); $server.StandardInput.Flush() }
function Receive {
    $line = $server.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(60000)) { throw 'the MCP server did not answer within 60 seconds' }
    if ($null -eq $line.Result) { throw 'the MCP server closed its output' }
    return $line.Result | ConvertFrom-Json          # anything that is not JSON on stdout fails here
}

$done = $false
try {
    Send '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"mcp-check","version":"1"}}}'
    $hello = Receive
    if ($hello.result.serverInfo.name -ne 'gamehitch') { throw 'initialize did not answer as gamehitch' }
    Send '{"jsonrpc":"2.0","method":"notifications/initialized"}'
    Send '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
    $names = (@((Receive).result.tools.name) | Sort-Object) -join ' '
    $expected = 'compare_recordings get_recording get_settings get_stutters get_timeline list_recordings propose_setting_change'
    if ($names -ne $expected) { throw "tools listed: $names" }
    Send '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_recordings","arguments":{}}}'
    $call = Receive
    if ($call.result.isError -or $call.result.content[0].text -notmatch 'no saved recordings') { throw 'list_recordings on an empty folder failed' }

    if ($KeepRunning) { $done = $true; return $server }

    $server.StandardInput.Close()
    if (-not $server.WaitForExit(30000)) { throw 'the MCP server did not exit when its input closed' }
    if ($server.ExitCode -ne 0) { throw "the MCP server exited with code $($server.ExitCode)" }
    if (Test-Path -LiteralPath (Join-Path $data 'recordings')) { throw 'the MCP server created the recordings folder' }
    $done = $true
    Write-Host "MCP server OK: $names"
}
finally {
    if (-not ($done -and $KeepRunning)) {
        if (-not $server.HasExited) { $server.Kill(); $server.WaitForExit(10000) | Out-Null }
        if (-not $done -and $errors.Wait(5000)) { Write-Host $errors.Result }
        Remove-Item -LiteralPath $data -Recurse -Force -ErrorAction SilentlyContinue
    }
}
