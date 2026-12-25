# Installer smoke test. For GitHub's Windows runner (elevated), not for a PC you use: it installs, upgrades and
# uninstalls GameBench under Program Files, and adds and removes the running account in "Performance Log Users".
#
#   pwsh -File build\installer\smoke-test.ps1 -SetupExe dist\GameBench-Setup-0.1.0.exe -Version 0.1.0
#
# Steps: silent install -> files, shortcut, Apps & features entry, autostart value, group membership, ACL (ordinary
# users cannot write to the install folder) -> --selfcheck from a clean environment -> the MCP server (--mcp) starts,
# lists its tools and exits -> upgrade over itself while an AI app keeps that server running (user data
# and membership survive) -> silent uninstall (program gone, user data kept, every registration removed).
param(
    [Parameter(Mandatory)][string]$SetupExe,
    [Parameter(Mandatory)][string]$Version,
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'GameBench')
)

$ErrorActionPreference = 'Stop'
# It ends by deleting %LOCALAPPDATA%\GameBench, which on a real PC holds the user's recordings.
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This test installs, uninstalls and deletes GameBench data. It runs only on a GitHub Actions runner.' }
$SetupExe = (Resolve-Path -LiteralPath $SetupExe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ('gb-smoke-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $work | Out-Null
$mcpCheck = Join-Path (Split-Path $PSScriptRoot -Parent) 'mcp-check.ps1'
$agent = $null
$failed = 0
$total = 0

function Check([string]$name, [bool]$ok, [string]$detail = '') {
    $script:total++
    if (-not $ok) { $script:failed++ }
    Write-Host ('{0}  {1}  {2}' -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $detail)
}

$me = [Security.Principal.WindowsIdentity]::GetCurrent()
$mySid = $me.User.Value
$uninstallKeyRoot = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall'
$runValue = "Registry::HKEY_USERS\$mySid\Software\Microsoft\Windows\CurrentVersion\Run"
$expectedRun = "`"$(Join-Path $InstallDir 'GameBench.exe')`" --background"
$sentinel = Join-Path $env:LOCALAPPDATA 'GameBench\recordings\smoke-sentinel.txt'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\GameBench.lnk'

function Get-AppUninstallEntry {
    Get-ChildItem $uninstallKeyRoot -ErrorAction SilentlyContinue | ForEach-Object { Get-ItemProperty $_.PSPath } |
        Where-Object { $_.DisplayName -eq 'GameBench' } | Select-Object -First 1
}

function Test-InPerfLogUsers {
    @(Get-LocalGroupMember -SID 'S-1-5-32-559' -ErrorAction SilentlyContinue | ForEach-Object { $_.SID.Value }) -contains $mySid
}

# Users, Authenticated Users and Everyone must not hold any write-type right on the install folder or its exe.
function Test-OrdinaryUsersCannotWrite([string]$path) {
    $writeMask = [Security.AccessControl.FileSystemRights]('WriteData, AppendData, WriteExtendedAttributes, WriteAttributes, Delete, ChangePermissions, TakeOwnership')
    $ordinary = @('S-1-5-32-545', 'S-1-5-11', 'S-1-1-0')
    $bad = @()
    # as SIDs: some names (app package accounts) can't be translated back
    foreach ($rule in (Get-Acl -LiteralPath $path).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -ne 'Allow') { continue }
        $sid = $rule.IdentityReference.Value
        if ($ordinary -contains $sid -and ([int]($rule.FileSystemRights -band $writeMask)) -ne 0) { $bad += "$($rule.IdentityReference): $($rule.FileSystemRights)" }
    }
    return $bad
}

function Invoke-Installer([string[]]$extra) {
    $setupLog = Join-Path $work ('setup-' + [guid]::NewGuid().ToString('N').Substring(0, 6) + '.log')
    $argList = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$setupLog`"") + $extra
    $p = Start-Process -FilePath $SetupExe -ArgumentList $argList -PassThru
    $null = $p.Handle                                                    # keeps the exit code readable
    $code = 'timeout'
    if ($p.WaitForExit(120000)) { $code = $p.ExitCode } else { & taskkill.exe /PID $p.Id /T /F | Out-Host }
    if (Test-Path -LiteralPath $setupLog) {
        Select-String -LiteralPath $setupLog -Pattern 'MCP server', 'RestartManager', 'in use' | ForEach-Object { Write-Host "      $($_.Line)" }
    }
    if ($code -ne 0) {                                                   # the log is deleted at the end, so show it now
        if (Test-Path -LiteralPath $setupLog) { Get-Content -LiteralPath $setupLog -Tail 60 | Out-Host } else { Write-Host '(Setup wrote no log)' }
    }
    return $code
}

try {
    if (-not ([Security.Principal.WindowsPrincipal]$me).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'the smoke test must run elevated (the runner is)'
    }

    # ---- 1. silent install -----------------------------------------------------------------------------------------
    Write-Host '== install'
    $rc = Invoke-Installer @()
    Check 'silent install exits 0' ($rc -eq 0) "code $rc"
    Check 'GameBench.exe installed' (Test-Path (Join-Path $InstallDir 'GameBench.exe'))
    Check 'PresentMon.exe installed' (Test-Path (Join-Path $InstallDir 'PresentMon.exe'))
    Check 'profiles installed' ((Get-ChildItem (Join-Path $InstallDir 'profiles') -Filter *.json -ErrorAction SilentlyContinue).Count -ge 4)
    Check 'installer helper installed' (Test-Path (Join-Path $InstallDir 'installer\Permissions.ps1'))
    $entry = Get-AppUninstallEntry
    Check 'Apps & features entry present' ($null -ne $entry) $(if ($entry) { "version $($entry.DisplayVersion)" })
    Check 'Apps & features version matches' ($entry -and $entry.DisplayVersion -eq $Version) "expected $Version"
    Check 'Start menu shortcut present' (Test-Path $shortcut)
    Check 'autostart value for the installing account' ((Get-ItemProperty -Path $runValue -Name GameBench -ErrorAction SilentlyContinue).GameBench -eq $expectedRun)
    Check 'recording group membership added' (Test-InPerfLogUsers)
    Check 'install folder not writable by ordinary users' (@(Test-OrdinaryUsersCannotWrite $InstallDir).Count -eq 0) ((Test-OrdinaryUsersCannotWrite $InstallDir) -join '; ')
    Check 'exe not writable by ordinary users' (@(Test-OrdinaryUsersCannotWrite (Join-Path $InstallDir 'GameBench.exe')).Count -eq 0) ((Test-OrdinaryUsersCannotWrite (Join-Path $InstallDir 'GameBench.exe')) -join '; ')

    # ---- 2. user data, then self-check from a clean environment ----------------------------------------------------
    New-Item -ItemType Directory -Force (Split-Path $sentinel) | Out-Null
    'keep me' | Set-Content -LiteralPath $sentinel -Encoding ascii
    $out = Join-Path $work 'selfcheck.txt'
    $psi = New-Object Diagnostics.ProcessStartInfo (Join-Path $InstallDir 'GameBench.exe')
    $psi.UseShellExecute = $false
    $psi.Arguments = "--selfcheck `"$out`""
    foreach ($v in 'DOTNET_ROOT', 'DOTNET_ROOT(x86)', 'DOTNET_MULTILEVEL_LOOKUP') { $psi.EnvironmentVariables.Remove($v) }
    $psi.EnvironmentVariables['PATH'] = ($psi.EnvironmentVariables['PATH'] -split ';' | Where-Object { $_ -notmatch 'dotnet' }) -join ';'
    $p2 = [Diagnostics.Process]::Start($psi)
    $ranOk = $p2.WaitForExit(120000) -and $p2.ExitCode -eq 0
    Check '--selfcheck runs without .NET on PATH' $ranOk "code $(if ($p2.HasExited) { $p2.ExitCode } else { 'timeout' })"
    $text = if (Test-Path $out) { Get-Content $out -Raw } else { '' }
    Check 'self-check finds PresentMon beside the exe' ($text -match 'PresentMon .*exists=True')
    Check 'self-check loads the profiles' ($text -match 'Profiles loaded: .*rocket-league')

    # ---- 3. the MCP server of the installed copy --------------------------------------------------------------------
    Write-Host '== MCP server'
    $mcpError = ''
    try { & $mcpCheck -Exe (Join-Path $InstallDir 'GameBench.exe') } catch { $mcpError = $_.Exception.Message }
    Check '--mcp starts, lists its tools and exits cleanly' (-not $mcpError) $mcpError

    # ---- 4. upgrade over itself -------------------------------------------------------------------------------------
    Write-Host '== upgrade over itself'
    # Three times: closing the server through Windows once took the build runner down with it, but not every time.
    foreach ($round in 1..3) {
        $agent = & $mcpCheck -Exe (Join-Path $InstallDir 'GameBench.exe') -KeepRunning
        $rc = Invoke-Installer @()
        Check "upgrade $round exits 0" ($rc -eq 0) "code $rc"
        Check "upgrade $round closes a running MCP server" ($agent -and $agent.WaitForExit(10000))
    }
    Check 'upgrade keeps the exe' (Test-Path (Join-Path $InstallDir 'GameBench.exe'))
    Check 'upgrade keeps user data' ((Test-Path $sentinel) -and ((Get-Content $sentinel -Raw).Trim() -eq 'keep me'))
    Check 'upgrade keeps the group membership' (Test-InPerfLogUsers)
    Check 'upgrade keeps the autostart value' ((Get-ItemProperty -Path $runValue -Name GameBench -ErrorAction SilentlyContinue).GameBench -eq $expectedRun)

    # ---- 5. silent uninstall -----------------------------------------------------------------------------------------
    Write-Host '== uninstall'
    $unins = Get-ChildItem -LiteralPath $InstallDir -Filter 'unins*.exe' | Select-Object -First 1
    Check 'uninstaller present' ($null -ne $unins)
    if ($unins) {
        $agent = & $mcpCheck -Exe (Join-Path $InstallDir 'GameBench.exe') -KeepRunning
        $u = Start-Process -FilePath $unins.FullName -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait -PassThru
        Check 'silent uninstall exits 0' ($u.ExitCode -eq 0) "code $($u.ExitCode)"
    }
    # Inno may finish deleting its own files a moment after the uninstaller returns.
    $deadline = (Get-Date).AddSeconds(60)
    while ((Test-Path $InstallDir) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 1 }
    Check 'Program Files folder removed' (-not (Test-Path $InstallDir)) $InstallDir
    Check 'Apps & features entry removed' ($null -eq (Get-AppUninstallEntry))
    Check 'Start menu shortcut removed' (-not (Test-Path $shortcut))
    Check 'autostart value removed' ($null -eq (Get-ItemProperty -Path $runValue -Name GameBench -ErrorAction SilentlyContinue).GameBench)
    Check 'group membership removed (setup added it)' (-not (Test-InPerfLogUsers))
    Check 'installer state key removed' (-not (Test-Path 'HKLM:\SOFTWARE\GameBench\Installer'))
    Check 'user data kept by a silent uninstall' (Test-Path $sentinel)
}
catch {
    $script:failed++; $script:total++
    Write-Host "FAIL  unexpected error: $($_.Exception.Message)"
}
finally {
    if ($agent -and -not $agent.HasExited) { $agent.Kill() }
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $env:LOCALAPPDATA 'GameBench') -Recurse -Force -ErrorAction SilentlyContinue   # runner only
}

Write-Host ''
Write-Host "$($total - $failed)/$total checks passed"
exit $(if ($failed -eq 0) { 0 } else { 1 })
