# Builds the release files into dist\ (not committed):
#   dist\app\                        self-contained win-x64 publish: the payload of the installer and of the portable zip
#   dist\GameBench-portable-<v>.zip  unzip anywhere and run GameBench.exe (no installer, no Start menu entry)
#   dist\GameBench-Setup-<v>.exe     per-machine installer, compiled only when Inno Setup 6 (ISCC.exe) is found
#   dist\SHA256SUMS.txt              SHA-256 of every file above (the format sha256sum uses)
#
#   powershell -ExecutionPolicy Bypass -File build\package.ps1 [-SkipTests] [-Dotnet <path to dotnet.exe>]
#
# The version comes from <Version> in Directory.Build.props and nowhere else.
# Works from paths with spaces, and in Windows PowerShell 5.1 or PowerShell 7.
#
# OPTIONAL CODE SIGNING: skipped entirely unless GAMEBENCH_SIGN_PFX is set.
#   GAMEBENCH_SIGN_PFX           path to a code-signing certificate (.pfx)
#   GAMEBENCH_SIGN_PFX_PASSWORD  its password (from a secret store; never commit it)
#   GAMEBENCH_SIGN_TIMESTAMP_URL RFC 3161 timestamp server (optional; default http://timestamp.digicert.com)
# Signed: GameBench.exe (before it is zipped and installed) and the installer.
param(
    [string]$Dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe",
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $root 'dist'
$app = Join-Path $dist 'app'
$installerScript = Join-Path $PSScriptRoot 'installer\GameBench.iss'

# ---- version: one place -------------------------------------------------------------------------------------------
$propsPath = Join-Path $root 'Directory.Build.props'
$version = ([xml](Get-Content -Raw -LiteralPath $propsPath)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Directory.Build.props <Version> must be x.y.z, got '$version'" }
$fileVersion = "$version.0"
Write-Host "GameBench $version"

if (-not (Test-Path -LiteralPath $Dotnet)) { $Dotnet = (Get-Command dotnet -ErrorAction Stop).Source }

# ---- helpers -------------------------------------------------------------------------------------------------------
function Get-Iscc {
    $onPath = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    foreach ($base in @(${env:ProgramFiles(x86)}, $env:ProgramFiles, $env:LOCALAPPDATA)) {
        if (-not $base) { continue }
        $candidate = Join-Path $base 'Inno Setup 6\ISCC.exe'
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    return $null
}

function Invoke-OptionalSigning([string]$file) {
    if (-not $env:GAMEBENCH_SIGN_PFX) { return }
    Write-Host "== signing $(Split-Path $file -Leaf)"
    $password = $env:GAMEBENCH_SIGN_PFX_PASSWORD
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 `
        -ArgumentList $env:GAMEBENCH_SIGN_PFX, $password, ([System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]'EphemeralKeySet')
    $ts = if ($env:GAMEBENCH_SIGN_TIMESTAMP_URL) { $env:GAMEBENCH_SIGN_TIMESTAMP_URL } else { 'http://timestamp.digicert.com' }
    $sig = Set-AuthenticodeSignature -FilePath $file -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $ts
    if ($sig.Status -ne 'Valid') { throw "signing failed for $file : $($sig.StatusMessage)" }
}

function Get-Hash-Line([string]$file) {
    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
    return "$hash  $(Split-Path $file -Leaf)"
}

# ---- 1. tests -------------------------------------------------------------------------------------------------------
if (-not $SkipTests) {
    Write-Host '== tests'
    & $Dotnet test "$(Join-Path $root 'tests\GameBench.Tests\GameBench.Tests.csproj')" -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'tests failed' }
}

# ---- 2. clean and publish -------------------------------------------------------------------------------------------
if (Test-Path -LiteralPath $dist) { Remove-Item -LiteralPath $dist -Recurse -Force }
New-Item -ItemType Directory -Force $app | Out-Null

Write-Host '== publish (self-contained, single file, win-x64)'
& $Dotnet publish "$(Join-Path $root 'src\GameBench.App\GameBench.App.csproj')" -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false "-p:Version=$version" `
    -o $app --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

foreach ($must in 'GameBench.exe', 'PresentMon.exe', 'profiles', 'ModelContextProtocol-LICENSE.txt') {
    if (-not (Test-Path -LiteralPath (Join-Path $app $must))) { throw "publish is missing $must" }
}
Invoke-OptionalSigning (Join-Path $app 'GameBench.exe')

Write-Host '== MCP server check (GameBench.exe --mcp)'
& (Join-Path $PSScriptRoot 'mcp-check.ps1') -Exe (Join-Path $app 'GameBench.exe')

# ---- 3. portable zip ------------------------------------------------------------------------------------------------
Write-Host '== portable zip'
$portable = Join-Path $dist "GameBench-portable-$version.zip"
Compress-Archive -Path (Join-Path $app '*') -DestinationPath $portable -Force

# ---- 4. installer ---------------------------------------------------------------------------------------------------
$setup = Join-Path $dist "GameBench-Setup-$version.exe"
$iscc = Get-Iscc
if ($iscc) {
    Write-Host "== installer ($iscc)"
    $isccArgs = @(
        "/DAppVersion=$version",
        "/DFileVersion=$fileVersion",
        "/DPayloadDir=$app",
        "/DOutputDir=$dist",
        $installerScript
    )
    & $iscc @isccArgs
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE" }
    if (-not (Test-Path -LiteralPath $setup)) { throw "Inno Setup did not produce $setup" }
    Invoke-OptionalSigning $setup
} else {
    Write-Host 'Inno Setup 6 (ISCC.exe) not found: installer NOT built. Install Inno Setup 6 and run this again.'
}

# ---- 5. checksums ---------------------------------------------------------------------------------------------------
$files = @($portable) + @(if (Test-Path -LiteralPath $setup) { $setup })
$lines = $files | ForEach-Object { Get-Hash-Line $_ }
$sums = Join-Path $dist 'SHA256SUMS.txt'
[IO.File]::WriteAllText($sums, ($lines -join "`n") + "`n")       # LF: sha256sum -c rejects names ending in CR

Write-Host ''
Get-ChildItem -LiteralPath $dist -File | ForEach-Object {
    '{0,-40} {1,8:N1} MB' -f $_.Name, ($_.Length / 1MB)
}
Write-Host "Done: $dist"
