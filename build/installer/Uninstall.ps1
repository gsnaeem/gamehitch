# GameBench uninstaller. Removes the program, shortcuts and the "Apps & features" entry.
# Your data (backups of game configs, captures, run history) lives in %LOCALAPPDATA%\GameBench and is kept unless -Purge is given.
param([switch]$Purge, [switch]$Quiet)

$TestMode = $env:GAMEBENCH_INSTALL_TEST -eq '1'     # CI: only touch $env:LOCALAPPDATA, no shortcuts/registry/popups
if ($TestMode) { $Quiet = $true }

$dst = Join-Path $env:LOCALAPPDATA 'Programs\GameBench'

# This script lives inside the folder it deletes: re-run from a temp copy.
if ($PSScriptRoot -eq $dst) {
    $tmp = Join-Path $env:TEMP 'GameBench-Uninstall.ps1'
    Copy-Item $PSCommandPath $tmp -Force
    $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $tmp); if ($Purge) { $a += '-Purge' }; if ($Quiet) { $a += '-Quiet' }
    Start-Process powershell.exe -ArgumentList $a -WindowStyle Hidden
    exit 0
}

if (-not $Quiet) {
    Add-Type -AssemblyName PresentationFramework
    if ([System.Windows.MessageBox]::Show('Remove GameBench?', 'GameBench', 'OKCancel', 'Question') -ne 'OK') { exit 0 }
}

Get-Process -Name GameBench -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$dst*" } | ForEach-Object { try { $_.Kill() } catch {} }
Start-Sleep 1
if (-not $TestMode) {
    foreach ($lnk in @((Join-Path ([Environment]::GetFolderPath('Programs')) 'GameBench.lnk'), (Join-Path ([Environment]::GetFolderPath('Desktop')) 'GameBench.lnk'))) {
        Remove-Item $lnk -Force -ErrorAction SilentlyContinue
    }
    Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\GameBench' -Recurse -Force -ErrorAction SilentlyContinue
}
Remove-Item $dst -Recurse -Force -ErrorAction SilentlyContinue
if ($Purge) { Remove-Item (Join-Path $env:LOCALAPPDATA 'GameBench') -Recurse -Force -ErrorAction SilentlyContinue }

if (-not $Quiet) {
    $kept = if (-not $Purge) { "`n`nYour game-config backups and capture history were kept in %LOCALAPPDATA%\GameBench." } else { '' }
    [System.Windows.MessageBox]::Show("GameBench was removed.$kept", 'GameBench', 'OK', 'Information') | Out-Null
}
