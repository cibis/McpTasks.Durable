# Verifies that nothing of a run is left in Azure (CLD-015).
#
#   powershell -File eng/azure/Test-AzureClean.ps1 -RunId <id>        # exit 0 = clean
#
# Looks for the run's resource group by name, for groups and resources tagged run-id=<id>, and for a
# soft-deleted Key Vault of the run (named from the run ID, Get-KeyVaultName; or tagged run-id when the
# service returns tags of deleted vaults), and for the run's subscription-level deployment record
# (mcptasks-<run id>, CLD-057). A soft-deleted vault counts as NOT clean until it is purged, a leftover
# deployment record until it is deleted (it pins the region of the next run with that ID).

[CmdletBinding()]
param([string]$RunId)

$ErrorActionPreference = 'Continue'
. "$PSScriptRoot/AzureCommon.ps1"

# Pure: takes the three observations and returns the verdict. Testable without Azure.
function Get-CleanVerdict {
    param([bool]$GroupExists, [object[]]$TaggedGroups = @(), [object[]]$TaggedResources = @(), [object[]]$DeletedVaults = @(), [string]$DeploymentRecord = '')
    $left = @()
    # The subscription-level deployment record outlives the group and pins its location (CLD-057).
    if ($DeploymentRecord) { $left += "subscription deployment record (az deployment sub delete --name $DeploymentRecord): $DeploymentRecord" }
    if ($GroupExists) { $left += 'resource group exists' }
    # A soft-deleted vault is not billed but keeps its name and must be purged (CLD-043).
    foreach ($v in @($DeletedVaults | Where-Object { $_ })) { $left += "soft-deleted key vault (purge it): $($v.name)" }
    foreach ($g in @($TaggedGroups | Where-Object { $_ })) { $left += "tagged group: $($g.name)" }
    foreach ($r in @($TaggedResources | Where-Object { $_ })) { $left += "tagged resource: $($r.id)" }
    return [pscustomobject]@{ Clean = ($left.Count -eq 0); Leftovers = $left }
}

function Test-AzureClean([string]$RunId) {
    $names = Get-RunNames $RunId
    $exists = (Invoke-Az -Arguments @('group', 'exists', '--name', $names.ResourceGroup) | Out-String).Trim() -eq 'true'
    $groups = ((Invoke-Az -Arguments @('group', 'list', '--tag', "run-id=$RunId", '--output', 'json')) -join "`n") | ConvertFrom-Json
    $resources = ((Invoke-Az -Arguments @('resource', 'list', '--tag', "run-id=$RunId", '--output', 'json')) -join "`n") | ConvertFrom-Json
    $deleted = Get-RunDeletedVaults -Deleted (Get-DeletedVaults) -RunId $RunId
    $record = if ($null -ne (Get-DeploymentRecord $RunId)) { $names.Deployment } else { '' }
    return Get-CleanVerdict -GroupExists $exists -TaggedGroups @($groups) -TaggedResources @($resources) -DeletedVaults @($deleted) -DeploymentRecord $record
}

if ($MyInvocation.InvocationName -ne '.') {
    if (-not $RunId) { throw '-RunId is required.' }
    $verdict = Test-AzureClean $RunId
    if ($verdict.Clean) { Write-Host "Clean: nothing of run $RunId is left."; exit 0 }
    Write-Host "NOT CLEAN: run $RunId left:"
    $verdict.Leftovers | ForEach-Object { Write-Host "  $_" }
    exit 1
}
