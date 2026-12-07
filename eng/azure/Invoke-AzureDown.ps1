# Deletes the run's resource group, purges the run's soft-deleted Key Vault (CLD-043), deletes the run's
# subscription-level deployment record (CLD-057) and verifies that nothing is left (CLD-014).
#
#   powershell -File eng/azure/Invoke-AzureDown.ps1 -RunId <id> [-Retries 3] [-RetrySeconds 20] [-DryRun]
#
# Exit 0 only when Test-AzureClean.ps1 finds nothing. Otherwise it retries, then fails loudly with the
# list of what remains. A group that does not exist is success.

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RunId,
    [int]$Retries = 3,
    [int]$RetrySeconds = 20,
    [switch]$DryRun
)

$ErrorActionPreference = 'Continue'
. "$PSScriptRoot/AzureCommon.ps1"
$savedRunId = $RunId
. "$PSScriptRoot/Test-AzureClean.ps1"   # its param block resets $RunId
$RunId = $savedRunId

$names = Get-RunNames $RunId
if ($DryRun) {
    Invoke-Az -DryRun -Arguments @('group', 'delete', '--name', $names.ResourceGroup, '--yes')
    Invoke-Az -DryRun -Arguments @('keyvault', 'purge', '--name', $names.KeyVault, '--location', '<location>')
    [void](Remove-DeploymentRecord -RunId $RunId -DryRun)
    Invoke-Az -DryRun -Arguments @('group', 'list', '--tag', "run-id=$RunId")
    return
}

$verdict = $null
for ($attempt = 1; $attempt -le ($Retries + 1); $attempt++) {
    $exists = (Invoke-Az -Arguments @('group', 'exists', '--name', $names.ResourceGroup) | Out-String).Trim() -eq 'true'
    if ($exists) {
        Write-Host "Deleting $($names.ResourceGroup) (attempt $attempt)"
        Invoke-Az -AllowFailure -Arguments @('group', 'delete', '--name', $names.ResourceGroup, '--yes') | Out-Null
    }
    # Deleting the group leaves the Key Vault soft-deleted: purge the run's vault (purge protection is off on
    # purpose, modules/key-vault.bicep), then verify.
    if (-not ((Invoke-Az -Arguments @('group', 'exists', '--name', $names.ResourceGroup) | Out-String).Trim() -eq 'true')) {
        Clear-DeletedVaults -Vaults @(Get-RunDeletedVaults -Deleted (Get-DeletedVaults) -RunId $RunId) | Out-Null
        # The subscription deployment record outlives the group and pins its location (the next Start in another
        # region fails with InvalidDeploymentLocation); it also holds the run's outputs. A missing record is fine.
        [void](Remove-DeploymentRecord -RunId $RunId)
    }
    $verdict = Test-AzureClean $RunId
    if ($verdict.Clean) { Write-Host "Clean: nothing of run $RunId is left."; exit 0 }
    Write-Host "Not clean yet: $($verdict.Leftovers -join '; ')"
    if ($attempt -le $Retries) { Start-Sleep -Seconds $RetrySeconds }
}
Write-Host "::error::Run $RunId left billable resources behind:"
$verdict.Leftovers | ForEach-Object { Write-Host "  $_" }
Write-Host 'The hourly sweeper deletes the group after its expires tag. Delete it by hand if that is too late.'
exit 1
