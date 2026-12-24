# Builds GameBench-Setup.exe (IExpress self-extracting installer) and GameBench-portable.zip into dist/.
#   powershell -ExecutionPolicy Bypass -File build\package.ps1
# Requires the .NET 10 SDK. Everything else (IExpress) ships with Windows.
param([string]$Dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe")

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $root 'dist'
$app = Join-Path $dist 'app'
$stage = Join-Path $dist 'installer-stage'
if (-not (Test-Path $Dotnet)) { $Dotnet = (Get-Command dotnet -ErrorAction Stop).Source }

Remove-Item $dist -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $app, $stage | Out-Null

Write-Host '== tests'
& $Dotnet test (Join-Path $root 'tests\GameBench.Tests') -v q --nologo | Select-Object -Last 3
if ($LASTEXITCODE -ne 0) { throw 'tests failed' }

Write-Host '== publish (self-contained, single file)'
& $Dotnet publish (Join-Path $root 'src\GameBench.App') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false -o $app --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
Get-ChildItem $app | Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize | Out-String | Write-Host

Write-Host '== portable zip'
Copy-Item (Join-Path $PSScriptRoot 'installer\Uninstall.ps1') $app
Compress-Archive -Path (Join-Path $app '*') -DestinationPath (Join-Path $dist 'GameBench-portable.zip') -Force

Write-Host '== installer'
# IExpress flattens folders, so the app ships as app.zip; Install.ps1 unpacks it itself.
Compress-Archive -Path (Join-Path $app '*') -DestinationPath (Join-Path $stage 'app.zip') -Force
Copy-Item (Join-Path $PSScriptRoot 'installer\Install.ps1'), (Join-Path $PSScriptRoot 'installer\Uninstall.ps1') $stage
Set-Content (Join-Path $stage 'setup.cmd') '@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "%~dp0Install.ps1"' -Encoding ascii

$setup = Join-Path $stage 'GameBench-Setup.exe'   # IExpress only works when sed, sources and target share one folder
$sed = Join-Path $stage 'setup.sed'
@"
[Version]
Class=IEXPRESS
SEDVersion=3
[Options]
PackagePurpose=InstallApp
ShowInstallProgramWindow=0
HideExtractAnimation=1
UseLongFileName=1
InsideCompressed=0
CAB_FixedSize=0
CAB_ResvCodeSigning=0
RebootMode=N
InstallPrompt=%InstallPrompt%
DisplayLicense=%DisplayLicense%
FinishMessage=%FinishMessage%
TargetName=%TargetName%
FriendlyName=%FriendlyName%
AppLaunched=%AppLaunched%
PostInstallCmd=%PostInstallCmd%
AdminQuietInstCmd=%AdminQuietInstCmd%
UserQuietInstCmd=%UserQuietInstCmd%
SourceFiles=SourceFiles
[Strings]
InstallPrompt=
DisplayLicense=
FinishMessage=
TargetName=$setup
FriendlyName=GameBench Setup
AppLaunched=cmd.exe /c .\setup.cmd
PostInstallCmd=<None>
AdminQuietInstCmd=
UserQuietInstCmd=
FILE0="setup.cmd"
FILE1="Install.ps1"
FILE2="Uninstall.ps1"
FILE3="app.zip"
[SourceFiles]
SourceFiles0=$stage\
[SourceFiles0]
%FILE0%=
%FILE1%=
%FILE2%=
%FILE3%=
"@ | Set-Content $sed -Encoding ascii

# IExpress does not understand quoted arguments, so the build path must not contain spaces.
if ($sed -match '\s') { throw "Build path contains spaces ($sed); clone the repo to a path without spaces to build the installer." }
$p = Start-Process -FilePath "$env:WINDIR\System32\iexpress.exe" -ArgumentList '/N', $sed, '/Q' -Wait -PassThru -WindowStyle Hidden
Write-Host "iexpress exit code $($p.ExitCode)"
for ($i = 0; $i -lt 60 -and -not (Test-Path $setup); $i++) { Start-Sleep 1 }
if (-not (Test-Path $setup)) { throw 'IExpress did not produce the installer' }
Start-Sleep 2
Move-Item $setup (Join-Path $dist 'GameBench-Setup.exe') -Force
$setup = Join-Path $dist 'GameBench-Setup.exe'

Get-ChildItem $dist -File | Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize | Out-String | Write-Host
Write-Host "Installer: $setup"
