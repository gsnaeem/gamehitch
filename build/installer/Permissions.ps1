# Adds or removes one user in the local "Performance Log Users" group, which lets GameBench read frame timing
# without an administrator prompt. Called by GameBench.iss while Setup or the uninstaller runs elevated.
#
#   -Action Add    -Sid S-1-5-21-...   exit 0 = added now, 3 = already a member (nothing changed), 1 = failed
#   -Action Remove -Sid S-1-5-21-...   exit 0 = removed now, 3 = was not a member, 1 = failed
#
# The group is named by its well-known SID (S-1-5-32-559), so this works on any Windows language. Only ordinary
# accounts (S-1-5-21-...) are accepted: the installer never passes a group, a service or a well-known SID here.
param(
    [Parameter(Mandatory)][ValidateSet('Add', 'Remove')][string]$Action,
    [Parameter(Mandatory)][string]$Sid
)

$ErrorActionPreference = 'Stop'
$PerfLogUsers = 'S-1-5-32-559'

function Write-Log($text) {
    $log = Join-Path $env:ProgramData 'GameBench\installer.log'
    try {
        New-Item -ItemType Directory -Force (Split-Path $log) | Out-Null
        "$([DateTime]::Now.ToString('s'))  permissions $Action $Sid  $text" | Add-Content -Path $log
    } catch { }
}

try {
    if ($Sid -notmatch '^S-1-5-21-[0-9-]+$') { Write-Log 'refused: not an ordinary account SID'; exit 1 }

    $isMember = {
        @(Get-LocalGroupMember -SID $PerfLogUsers -ErrorAction Stop | ForEach-Object { $_.SID.Value }) -contains $Sid
    }

    if ($Action -eq 'Add') {
        if (& $isMember) { Write-Log 'already a member'; exit 3 }
        & net.exe localgroup "*$PerfLogUsers" "*$Sid" /add | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Log "net localgroup /add failed: $LASTEXITCODE"; exit 1 }
        if (-not (& $isMember)) { Write-Log 'added but not visible as a member'; exit 1 }
        Write-Log 'added'
        exit 0
    }

    if (-not (& $isMember)) { Write-Log 'not a member'; exit 3 }
    & net.exe localgroup "*$PerfLogUsers" "*$Sid" /delete | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Log "net localgroup /delete failed: $LASTEXITCODE"; exit 1 }
    Write-Log 'removed'
    exit 0
}
catch {
    Write-Log "error: $($_.Exception.Message)"
    exit 1
}
