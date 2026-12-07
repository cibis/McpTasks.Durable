# Lists your on-demand Azure environments (CLD-051): resource groups tagged purpose=mcptasks-dev with YOUR owner
# tag, their expiry, age, an estimate of the cost so far, and the local secrets files (names only, never content).
#
#   .\eng\azure\Show-AzureEnv.ps1 [-Subscription <name or id>] [-DryRun]
#
# It also says whether a runtime board runs for an environment (CLD-062). It only reads. It warns about environments past their expiry and about environments running more than 24 hours,
# and never deletes anything: an environment older than its expiry is only reported (Stop-AzureEnv.ps1 drops it).
# The cost is an estimate from list prices (deploy/azure/prices.json) and the age, not a bill.

[CmdletBinding()]
param(
    [string]$Subscription = '',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/AzureEnvCommon.ps1"

$account = Get-EnvAccount -Subscription $Subscription -DryRun:$DryRun
$localNames = @(Get-LocalEnvNames)
$r = Invoke-AzProbe -DryRun:$DryRun -Arguments @('group', 'list', '--tag', 'purpose=mcptasks-dev', '--output', 'json', '--subscription', $account.Id)
if ($DryRun) {
    Write-Host '[dry-run] a real run prints one row per environment of yours and the local secrets files:'
    Write-Host "  local secrets files: $(if ($localNames.Count) { $localNames -join ', ' } else { '(none)' })"
    Write-Host '  runtime boards: for each local environment, whether its board runs (PID file under .secrets/board-<name>/)'
    exit 0
}
if ($r.Exit -ne 0) { throw 'Could not list the resource groups: check `az login` and your permissions.' }
$groups = if ($r.Output) { @($r.Output | ConvertFrom-Json) } else { @() }
$mine = @(Get-OwnedDevGroups -Groups $groups -Owner $account.User)
$prices = Get-EnvPrices
$now = [datetime]::UtcNow

Write-Host "Subscription: $($account.Name) ($($account.Id))"
if ($mine.Count -eq 0) { Write-Host 'No environment of yours in Azure.' }
$warned = 0
foreach ($g in $mine) {
    $row = Get-EnvRow -Group $g -Now $now -Prices $prices
    $exp = if ($row.Expires) { $row.Expires.ToString('yyyy-MM-dd HH:mm') + ' UTC' } else { '?' }
    $age = if ($null -ne $row.AgeHours) { "$($row.AgeHours) h" } else { '?' }
    $cost = if ($null -ne $row.CostSoFarUsd) { ('about {0:N2} USD so far' -f $row.CostSoFarUsd) } else { 'cost unknown (tags missing)' }
    Write-Host ("  {0,-16} {1,-9} {2}x{3,-3} {4,-12} expires {5}  age {6}  {7}" -f $row.Name, $row.Profile, $row.Databases, $row.Sku, $row.Location, $exp, $age, $cost)
    foreach ($w in $row.Warnings) { Write-Host "    WARNING: $w"; $warned++ }
}
$orphans = @($localNames | Where-Object { $n = $_; -not @($mine | Where-Object { $_.tags.'env-name' -ceq $n }).Count })
if ($localNames.Count -gt 0) {
    Write-Host "Local secrets files (.secrets/): $($localNames -join ', ')"
    if ($orphans.Count -gt 0) { Write-Host "  No environment in Azure for: $($orphans -join ', '). The file is stale: Stop-AzureEnv.ps1 -Name <name> cleans up and removes it." }
}
foreach ($n in $localNames) {
    $bs = Get-EnvBoardStatus -Name $n
    if ($bs.Running) { Write-Host "Runtime board of ${n}: running at $($bs.Url) (PID $($bs.Pid)); stop it with Show-AzureBoard.ps1 -Name $n -Stop" }
    elseif ($bs.HasState) { Write-Host "Runtime board of ${n}: not running (stale state; Show-AzureBoard.ps1 -Name $n -Stop cleans it)" }
}
if ($warned -gt 0) { Write-Host "$warned warning(s): cost runs while an environment exists. Drop with .\eng\azure\Stop-AzureEnv.ps1 -Name <name>." }
exit 0
