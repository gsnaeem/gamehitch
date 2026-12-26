# Adds or removes one user in the local "Performance Log Users" group, which lets GameHitch read frame timing
# without an administrator prompt. Called by GameHitch.iss while Setup or the uninstaller runs elevated.
#
#   -Action Add    -Sid S-1-5-21-...   exit 0 = added now, 3 = already a member (nothing changed), 1 = failed
#   -Action Remove -Sid S-1-5-21-...   exit 0 = removed now, 3 = was not a member, 1 = failed
#
# The group is named by its well-known SID (S-1-5-32-559), so this works on any Windows language. Only ordinary
# accounts (S-1-5-21-..., or S-1-12-1-... for Microsoft Entra) are accepted: the installer never passes a group, a service or a well-known SID here.
param(
    [Parameter(Mandatory)][ValidateSet('Add', 'Remove')][string]$Action,
    [Parameter(Mandatory)][string]$Sid
)

$ErrorActionPreference = 'Stop'
$PerfLogUsers = 'S-1-5-32-559'

function Write-Log($text) {
    $log = Join-Path $env:ProgramData 'GameHitch\installer.log'
    try {
        New-Item -ItemType Directory -Force (Split-Path $log) | Out-Null
        "$([DateTime]::Now.ToString('s'))  permissions $Action $Sid  $text" | Add-Content -Path $log
    } catch { }
}

try {
    if ($Sid -notmatch '^S-1-(5-21|12-1)-[0-9-]+$') { Write-Log 'refused: not an ordinary account SID'; exit 1 }

    # The cmdlets take both sides by SID. Listing the members first is avoided on purpose: Get-LocalGroupMember fails
    # outright when the group holds an account that no longer exists.
    if ($Action -eq 'Add') {
        try { Add-LocalGroupMember -SID $PerfLogUsers -Member $Sid }
        catch [Microsoft.PowerShell.Commands.MemberExistsException] { Write-Log 'already a member'; exit 3 }
        Write-Log 'added'
        exit 0
    }

    try { Remove-LocalGroupMember -SID $PerfLogUsers -Member $Sid }
    catch [Microsoft.PowerShell.Commands.MemberNotFoundException] { Write-Log 'not a member'; exit 3 }
    Write-Log 'removed'
    exit 0
}
catch {
    Write-Log "error: $($_.Exception.Message)"
    exit 1
}
