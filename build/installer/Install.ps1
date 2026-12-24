# GameBench per-user installer. No administrator rights needed.
# Installs to %LOCALAPPDATA%\Programs\GameBench, adds Start Menu + Desktop shortcuts and an "Apps & features" entry.
# The payload is either an 'app' folder or 'app.zip' next to this script (the IExpress setup ships app.zip).
param([switch]$Quiet, [switch]$NoLaunch)

# Test mode (CI): install under $env:LOCALAPPDATA only - no shortcuts, no registry entry, no popups, no launch.
$TestMode = $env:GAMEBENCH_INSTALL_TEST -eq '1'
if ($TestMode) { $Quiet = $true; $NoLaunch = $true }

$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$dst = Join-Path $env:LOCALAPPDATA 'Programs\GameBench'
$app = Join-Path $dst 'GameBench.exe'
$log = Join-Path $env:TEMP 'GameBench-install.log'

function Log($m) { "$([DateTime]::Now.ToString('s'))  $m" | Add-Content $log }

try {
    Log "Installing from $src to $dst (test mode: $TestMode)"

    $payload = Join-Path $src 'app'
    $tmpPayload = $null
    if (-not (Test-Path (Join-Path $payload 'GameBench.exe'))) {
        $zip = Join-Path $src 'app.zip'
        if (-not (Test-Path $zip)) { throw "Installer payload missing (no app folder or app.zip in $src)" }
        $tmpPayload = Join-Path $env:TEMP ('gb-payload-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        Log "Unpacking $zip"
        Expand-Archive -Path $zip -DestinationPath $tmpPayload -Force
        $payload = $tmpPayload
    }
    if (-not (Test-Path (Join-Path $payload 'GameBench.exe'))) { throw "GameBench.exe not found in payload $payload" }

    # Close a running copy (upgrade). Its elevated capture helper cannot be killed from here, but it exits by itself when the main window is gone.
    $running = @(Get-Process -Name GameBench -ErrorAction SilentlyContinue)
    foreach ($proc in $running) {
        try { if ($proc.MainWindowHandle -ne 0) { $proc.CloseMainWindow() | Out-Null; Start-Sleep 1 } } catch { }
        try { if (-not $proc.HasExited) { $proc.Kill() } } catch { Log "Could not stop GameBench pid $($proc.Id) (probably the elevated helper; it exits with the main app)." }
    }
    for ($i = 0; $i -lt 15 -and @(Get-Process -Name GameBench -ErrorAction SilentlyContinue).Count -gt 0; $i++) { Start-Sleep 1 }
    if (@(Get-Process -Name GameBench -ErrorAction SilentlyContinue).Count -gt 0) { throw 'GameBench is still running. Close it (including from the system tray / Task Manager) and run the installer again.' }

    New-Item -ItemType Directory -Force $dst | Out-Null
    Copy-Item -Path (Join-Path $payload '*') -Destination $dst -Recurse -Force
    Copy-Item (Join-Path $src 'Uninstall.ps1') $dst -Force
    if ($tmpPayload) { Remove-Item $tmpPayload -Recurse -Force -ErrorAction SilentlyContinue }

    if (-not $TestMode) {
        $ws = New-Object -ComObject WScript.Shell
        foreach ($lnk in @(
            (Join-Path ([Environment]::GetFolderPath('Programs')) 'GameBench.lnk'),
            (Join-Path ([Environment]::GetFolderPath('Desktop')) 'GameBench.lnk'))) {
            $s = $ws.CreateShortcut($lnk); $s.TargetPath = $app; $s.WorkingDirectory = $dst; $s.Description = 'GameBench'; $s.Save()
        }

        $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\GameBench'
        New-Item -Path $key -Force | Out-Null
        $ver = (Get-Item $app).VersionInfo.ProductVersion
        $props = @{
            DisplayName     = 'GameBench'
            DisplayVersion  = $ver
            Publisher       = 'GameBench'
            InstallLocation = $dst
            DisplayIcon     = $app
            UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$dst\Uninstall.ps1`""
            NoModify        = 1
            NoRepair        = 1
        }
        foreach ($k in $props.Keys) { New-ItemProperty -Path $key -Name $k -Value $props[$k] -Force | Out-Null }
    }

    Log 'Install complete'
    if (-not $NoLaunch) { Start-Process $app -WorkingDirectory $dst }
    if (-not $Quiet) {
        Add-Type -AssemblyName PresentationFramework
        [System.Windows.MessageBox]::Show("GameBench was installed to`n$dst`n`nA shortcut was added to your Desktop and Start Menu.", 'GameBench', 'OK', 'Information') | Out-Null
    }
    exit 0
}
catch {
    Log "FAILED: $_"
    if (-not $Quiet) {
        Add-Type -AssemblyName PresentationFramework
        [System.Windows.MessageBox]::Show("Installation failed:`n$_`n`nLog: $log", 'GameBench', 'OK', 'Error') | Out-Null
    }
    exit 1
}
