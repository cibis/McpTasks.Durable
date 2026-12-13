# Drops an on-demand Azure environment (CLD-050), with your OWN `az login`.
#
#   .\eng\azure\Stop-AzureEnv.ps1 -Name dev1            # one environment
#   .\eng\azure\Stop-AzureEnv.ps1 -All                  # every environment of YOURS (purpose=mcptasks-dev, owner = you)
#   add -Yes to skip the confirmation, -DryRun to print the az commands only
#
# A runtime board started for the environment (Start-AzureEnv.ps1 -WithBoard, Show-AzureBoard.ps1) is stopped first, by
# its PID file, and its local files are removed (CLD-062).
#
# Shows what will be deleted (the resource group with everything in it including the container registry, the
# soft-deleted Key Vault that is purged afterwards, the subscription-level deployment record that would pin the
# region of the next Start, the local secrets file), asks `Delete? (y/N)` unless -Yes, then runs
# Invoke-AzureDown.ps1 (delete the group, purge the vault, delete the deployment record, verify with
# Test-AzureClean.ps1 including the deleted-vault list and the record, retry). The local file
# .secrets/azure-env-<name>.json is removed only when nothing is left. Exit 0 only when nothing is left; otherwise
# it exits 1 and prints the commands to finish by hand. Safe to run twice and after a partial Start.
#
# A group is deleted only when it carries purpose=mcptasks-dev, env-name=<name> and your owner tag: a CI group
# (purpose=mcptasks-ci), an untagged group or a group of someone else is refused, never deleted.

[CmdletBinding(DefaultParameterSetName = 'One')]
param(
    [Parameter(Mandatory, ParameterSetName = 'One')][string]$Name,
    [Parameter(Mandatory, ParameterSetName = 'All')][switch]$All,
    [string]$Subscription = '',
    [int]$Retries = 3,
    [int]$RetrySeconds = 20,
    [switch]$Yes,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/AzureEnvCommon.ps1"

if ($PSCmdlet.ParameterSetName -eq 'One') { Assert-EnvName $Name }
$account = Get-EnvAccount -Subscription $Subscription -DryRun:$DryRun
Write-Host "Subscription: $($account.Name) ($($account.Id))"

# 1. Which environments (and, for a named one, the tag guard).
$targets = @()   # { Name; Exists }
if ($PSCmdlet.ParameterSetName -eq 'All') {
    $r = Invoke-AzProbe -DryRun:$DryRun -Arguments @('group', 'list', '--tag', 'purpose=mcptasks-dev', '--output', 'json', '--subscription', $account.Id)
    if ($DryRun) { Write-Host '[dry-run] -All deletes the groups of this list that carry your owner tag; the real list is read at run time.' }
    else {
        if ($r.Exit -ne 0) { throw 'Could not list the resource groups: check `az login` and your permissions.' }
        $groups = if ($r.Output) { @($r.Output | ConvertFrom-Json) } else { @() }
        foreach ($g in Get-OwnedDevGroups -Groups $groups -Owner $account.User) { $targets += [pscustomobject]@{ Name = [string]$g.tags.'env-name'; Exists = $true } }
        if ($targets.Count -eq 0) { Write-Host 'No environment of yours (purpose=mcptasks-dev, your owner tag) found. Nothing to delete.'; exit 0 }
    }
}
else {
    $rg = (Get-RunNames (Get-EnvRunId $Name)).ResourceGroup
    $r = Invoke-AzProbe -DryRun:$DryRun -Arguments @('group', 'show', '--name', $rg, '--output', 'json', '--subscription', $account.Id)
    if ($DryRun) { Write-Host '[dry-run] the tag guard (purpose=mcptasks-dev, env-name, owner) is checked here in a real run.'; $targets += [pscustomobject]@{ Name = $Name; Exists = $true } }
    elseif ($r.Exit -ne 0 -or -not $r.Output) {
        Write-Host "Resource group $rg was not found (already deleted, never created, or another subscription). Cleaning up what may be left."
        $targets += [pscustomobject]@{ Name = $Name; Exists = $false }
    }
    else {
        try { Assert-DevGroupDeletable -Group ($r.Output | ConvertFrom-Json) -Name $Name -Owner $account.User }
        catch { Write-Host "ERROR: $($_.Exception.Message)"; exit 1 }
        $targets += [pscustomobject]@{ Name = $Name; Exists = $true }
    }
}

# 2. What will be deleted.
Write-Host '== will be deleted'
foreach ($t in $targets) {
    $n = Get-RunNames (Get-EnvRunId $t.Name)
    $file = Get-EnvSecretsPath -Name $t.Name
    Write-Host "  environment $($t.Name): resource group $($n.ResourceGroup)$(if (-not $t.Exists) { ' (not found)' })"
    Write-Host "    then the soft-deleted Key Vault $($n.KeyVault) is purged (if the hosting profile created it),"
    Write-Host "    the subscription deployment record $($n.Deployment) is deleted (it would pin the region of the next Start; a missing record is fine; the container registry and a Service Bus namespace are part of the group), and"
    Write-Host "    the local secrets file $file$(if (-not (Test-Path -LiteralPath $file)) { ' (not present)' }) is removed once nothing is left."
    $bs = Get-EnvBoardStatus -Name $t.Name
    Write-Host "    a runtime board of this environment is stopped FIRST (its PID file; $(if ($bs.Running) { "running now: $($bs.Url), PID $($bs.Pid)" } else { 'none running now' })) and its local files removed."
}
if ($DryRun) { Write-Host '[dry-run] no confirmation asked.' }
elseif (-not (Confirm-EnvAction -Prompt 'Delete? (y/N)' -Yes:$Yes)) { Write-Host 'Cancelled. Nothing was deleted.'; exit 1 }
Set-EnvSubscription -Subscription $Subscription -DryRun:$DryRun

# 3. Delete, purge, verify (the CI teardown script), then the local file.
$failed = @()
foreach ($t in $targets) {
    $runId = Get-EnvRunId $t.Name
    $n = Get-RunNames $runId
    Write-Host "== dropping $($t.Name)"
    # The board goes first: it holds a connection to the database that is about to be deleted (CLD-062).
    if ($DryRun) { Write-Host "[dry-run] a running board of $($t.Name) would be stopped first (PID file .secrets/board-$($t.Name)/board.json), its files removed" }
    else {
        $boardMsg = Stop-EnvBoard -Name $t.Name
        if ($boardMsg) { Write-Host "Runtime board: $boardMsg" }
    }
    if ($DryRun) { Invoke-Az -DryRun -Arguments @('keyvault', 'list-deleted', '--resource-type', 'vault', '--output', 'json') }
    $global:LASTEXITCODE = 0
    & "$PSScriptRoot/Invoke-AzureDown.ps1" -RunId $runId -Retries $Retries -RetrySeconds $RetrySeconds -DryRun:$DryRun
    $code = $LASTEXITCODE
    if ($DryRun) { Write-Host "[dry-run] then the file $(Get-EnvSecretsPath -Name $t.Name) would be removed"; continue }
    if ($code -ne 0) { $failed += $t; continue }
    $file = Get-EnvSecretsPath -Name $t.Name
    if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force; Write-Host "Removed $file" }
}

if ($failed.Count -gt 0) {
    Write-Host ''
    Write-Host "ERROR: NOT CLEAN. Something of $(($failed | ForEach-Object { $_.Name }) -join ', ') is left and may still bill. The secrets file was kept."
    foreach ($t in $failed) {
        $n = Get-RunNames (Get-EnvRunId $t.Name)
        Write-Host "  az group delete --name $($n.ResourceGroup) --yes"
        Write-Host "  az keyvault list-deleted --resource-type vault --query `"[?name=='$($n.KeyVault)']`""
        Write-Host "  az keyvault purge --name $($n.KeyVault) --location <location printed by the line above>"
        Write-Host "  az deployment sub delete --name $($n.Deployment)"
        Write-Host "  then run again: .\eng\azure\Stop-AzureEnv.ps1 -Name $($t.Name)"
    }
    exit 1
}
if (-not $DryRun) { Write-Host 'Done: nothing is left.' }
exit 0
