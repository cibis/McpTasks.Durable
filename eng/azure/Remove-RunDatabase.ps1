# Deletes the databases of one test phase (CLD-013). Run it under `if: always()` right after the phase,
# so the billed hour of each database ends with the phase. Failures are reported, not hidden; the run's
# final Invoke-AzureDown.ps1 removes anything left.
#
#   powershell -File eng/azure/Remove-RunDatabase.ps1 -RunId <id> -Names g1,g2 [-DryRun]

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RunId,
    [Parameter(Mandatory)][string[]]$Names,
    [switch]$DryRun
)

$ErrorActionPreference = 'Continue'
. "$PSScriptRoot/AzureCommon.ps1"

$n = Get-RunNames $RunId
$failed = 0
foreach ($name in $Names) {
    if ($name -cnotmatch '^[a-z0-9][a-z0-9-]{0,39}$') { throw "Invalid database name '$name'." }
    Invoke-Az -DryRun:$DryRun -AllowFailure -Arguments @('sql', 'db', 'delete', '--resource-group', $n.ResourceGroup,
        '--server', $n.SqlServer, '--name', $name, '--yes') | Out-Null
    if (-not $DryRun -and $LASTEXITCODE -ne 0) { Write-Host "::warning::Could not delete database $name"; $failed++ }
}
if ($failed) { exit 1 }
