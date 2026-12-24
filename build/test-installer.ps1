# End-to-end installer test with no side effects on the real machine:
# runs dist\GameBench-Setup.exe with LOCALAPPDATA redirected to a temp folder (and GAMEBENCH_INSTALL_TEST=1: no shortcuts, no registry, no popups),
# then runs the INSTALLED exe's --selfcheck from a clean environment (no .NET on PATH), then runs the uninstaller.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$setup = Join-Path $root 'dist\GameBench-Setup.exe'
if (-not (Test-Path $setup)) { throw "Build first: $setup not found" }

$fake = Join-Path $env:TEMP ('gb-install-test-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory $fake | Out-Null
$results = [ordered]@{}
function Check($name, $ok, $detail = '') { $results[$name] = $ok; Write-Host ("{0}  {1}  {2}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $detail) }

try {
    # real LOCALAPPDATA kept for the process image, only the variable the scripts read is redirected
    $psi = New-Object Diagnostics.ProcessStartInfo $setup
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables['LOCALAPPDATA'] = $fake
    $psi.EnvironmentVariables['GAMEBENCH_INSTALL_TEST'] = '1'
    $p = [Diagnostics.Process]::Start($psi)
    $p.WaitForExit(180000) | Out-Null
    Check 'setup exited' $p.HasExited "code $($p.ExitCode)"

    $dst = Join-Path $fake 'Programs\GameBench'
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Path (Join-Path $dst 'GameBench.exe')) -and (Get-Date) -lt $deadline) { Start-Sleep 1 }   # setup.cmd runs detached from the IExpress stub
    Check 'GameBench.exe installed' (Test-Path (Join-Path $dst 'GameBench.exe'))
    Check 'PresentMon.exe installed' (Test-Path (Join-Path $dst 'PresentMon.exe'))
    Check 'profiles installed' ((Get-ChildItem (Join-Path $dst 'profiles') -Filter *.json -ErrorAction SilentlyContinue).Count -ge 4)
    Check 'uninstaller installed' (Test-Path (Join-Path $dst 'Uninstall.ps1'))

    # run the installed app from a clean environment: self-contained means it must not need .NET anywhere
    $out = Join-Path $fake 'selfcheck.txt'
    $psi2 = New-Object Diagnostics.ProcessStartInfo (Join-Path $dst 'GameBench.exe')
    $psi2.UseShellExecute = $false
    $psi2.Arguments = "--selfcheck `"$out`""
    foreach ($v in 'DOTNET_ROOT', 'DOTNET_ROOT(x86)', 'DOTNET_MULTILEVEL_LOOKUP') { $psi2.EnvironmentVariables.Remove($v) }
    $psi2.EnvironmentVariables['PATH'] = ($psi2.EnvironmentVariables['PATH'] -split ';' | Where-Object { $_ -notmatch 'dotnet' }) -join ';'
    $psi2.EnvironmentVariables['LOCALAPPDATA'] = $fake
    $p2 = [Diagnostics.Process]::Start($psi2)
    Check 'installed exe ran without .NET on PATH' ($p2.WaitForExit(120000) -and $p2.ExitCode -eq 0) "code $($p2.ExitCode)"
    $text = if (Test-Path $out) { Get-Content $out -Raw } else { '' }
    Check 'selfcheck found PresentMon beside the exe' ($text -match 'PresentMon .*exists=True')
    Check 'selfcheck loaded profiles' ($text -match 'Profiles loaded: .*rocket-league')
    Check 'selfcheck found games' ($text -match '== Library')

    # uninstall
    $psi3 = New-Object Diagnostics.ProcessStartInfo 'powershell.exe'
    $psi3.UseShellExecute = $false
    $psi3.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$dst\Uninstall.ps1`" -Quiet"
    $psi3.EnvironmentVariables['LOCALAPPDATA'] = $fake
    $psi3.EnvironmentVariables['GAMEBENCH_INSTALL_TEST'] = '1'
    $p3 = [Diagnostics.Process]::Start($psi3); $p3.WaitForExit(60000) | Out-Null
    $deadline = (Get-Date).AddSeconds(30)
    while ((Test-Path $dst) -and (Get-Date) -lt $deadline) { Start-Sleep 1 }
    Check 'uninstall removed the program folder' (-not (Test-Path $dst))
}
finally {
    Remove-Item $fake -Recurse -Force -ErrorAction SilentlyContinue
}
$failed = @($results.GetEnumerator() | Where-Object { -not $_.Value }).Count
Write-Host "`n$($results.Count - $failed)/$($results.Count) checks passed"
exit $(if ($failed) { 1 } else { 0 })
