# Cost guard of a run (CLD-017): estimate from resource-hours and the list prices in
# deploy/azure/prices.json; exit 1 above -BudgetUsd. Azure cost data arrives hours late, so a run cannot
# read its own bill: this is an upper bound from the planned resource-hours (the job time limits keep each
# phase inside one billed hour; the real bill is checked the next day).
#
#   powershell -File eng/azure/Get-RunCostEstimate.ps1 -Tier full -Groups 4 [-GroupSku S2] [-Stage2 [-SystemMinutes 90] [-SystemSku S2]] [-BudgetUsd 1.00]
#   powershell -File eng/azure/Get-RunCostEstimate.ps1 -UsageFile usage.json
#
# Usage file: {"databases":[{"name":"g1","sku":"S2","hours":0.7}],
#   "containerApps":[{"name":"app","replicas":3,"vcpu":0.5,"memoryGiB":1,"activeMinutes":45}],
#   "environmentHours":1,"keyVaultOperations":10000,"containerRegistryDays":1,
#   "serviceBusHours":1,"runnerMinutes":125}
#   (keyVaultOperations, containerRegistryDays and serviceBusHours optional)
# Databases are billed per started hour, each separately.

[CmdletBinding()]
param(
    [ValidateSet('fast', 'full')][string]$Tier = 'full',
    [int]$Groups = 4,
    [ValidateSet('S0', 'S1', 'S2', 'S3')][string]$GroupSku = 'S2',
    [switch]$Stage2,
    [int]$SystemMinutes = 90,
    [ValidateSet('S0', 'S1', 'S2', 'S3')][string]$SystemSku = 'S2',
    [string]$UsageFile = '',
    [int]$RunnerMinutes = 0,
    [double]$BudgetUsd = 1.00,
    [string]$PricesFile = ''
)

$ErrorActionPreference = 'Stop'
if (-not $PricesFile) {
    # not in the param default: $PSScriptRoot is not reliable there in Windows PowerShell 5.1
    $PricesFile = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'deploy/azure/prices.json'
}

# The usage of the standard runs (CLD-017).
# Stage 2 (CLD-017): the sample server runs SystemMinutes with 3 replicas; the system database lives
# SystemMinutes + 20 (create, migrate, wait, delete) and the environment SystemMinutes + 10, both billed per
# started hour. No load-client app: LT-L2 is skipped on Azure (CLD-028). The default 90 minutes covers
# LT-L3 (four rows of about 15 minutes), CH-15 and one revision restart per scenario.
function New-StandardUsage {
    param([string]$Tier, [int]$Groups = 4, [string]$GroupSku = 'S2', [bool]$Stage2 = $true,
        [int]$SystemMinutes = 90, [string]$SystemSku = 'S2')
    $dbs = @()
    if ($Tier -eq 'fast') {
        $dbs += [pscustomobject]@{ name = 'fast'; sku = 'S2'; hours = 1 }
        return [pscustomobject]@{ databases = $dbs; containerApps = @(); environmentHours = 0; runnerMinutes = 0 }
    }
    $dbs += [pscustomobject]@{ name = 'fast'; sku = 'S2'; hours = 1 }
    for ($i = 1; $i -le $Groups; $i++) { $dbs += [pscustomobject]@{ name = "g$i"; sku = $GroupSku; hours = 1 } }
    $apps = @(); $envHours = 0; $kvOps = 0
    if ($Stage2) {
        # Generous: a run wraps and unwraps a handful of times (a few dozen operations).
        $kvOps = 10000
        $dbs += [pscustomobject]@{ name = 'system'; sku = $SystemSku; hours = ($SystemMinutes + 20) / 60.0 }
        $apps += [pscustomobject]@{ name = 'sample'; replicas = 3; vcpu = 0.5; memoryGiB = 1; activeMinutes = $SystemMinutes }
        $apps += [pscustomobject]@{ name = 'migrate'; replicas = 1; vcpu = 0.25; memoryGiB = 0.5; activeMinutes = 5 }
        $envHours = ($SystemMinutes + 10) / 60.0
    }
    return [pscustomobject]@{ databases = $dbs; containerApps = $apps; environmentHours = $envHours; keyVaultOperations = $kvOps; runnerMinutes = 0 }
}

# Pure. Returns { Lines; AzureUsd; RunnerMinutes; RunnerUsd; DatabaseCount }.
function Get-RunCostEstimate {
    param([object]$Usage, [object]$Prices)
    $lines = @()
    $total = 0.0
    foreach ($db in @($Usage.databases | Where-Object { $_ })) {
        # Serverless database (scale-to-zero profile, CLD-092): minimum vCores x the vCore-hour price per ACTIVE hour; the
        # caller counts it active for the whole period (a safe over-estimate), a paused database costs storage only.
        if ($db.PSObject.Properties['serverless'] -and $db.serverless) {
            if (-not $Prices.PSObject.Properties['sqlServerless']) { throw 'No serverless database price in prices.json.' }
            $cost = [double]$db.hours * [double]$Prices.sqlServerless.minVcores * [double]$Prices.sqlServerless.vcoreHourGen5
            $total += $cost
            $lines += [pscustomobject]@{ Item = "database $($db.name) serverless $($Prices.sqlServerless.minVcores) vCore x $([math]::Round([double]$db.hours, 3)) active h"; Usd = [math]::Round($cost, 4) }
            continue
        }
        $perDay = $Prices.sqlDtuPerDay.($db.sku)
        if ($null -eq $perDay) { throw "No price for sku '$($db.sku)'." }
        $billedHours = [math]::Ceiling([double]$db.hours)   # per started hour, per database
        $cost = $billedHours * $perDay / 24.0
        $total += $cost
        $lines += [pscustomobject]@{ Item = "database $($db.name) $($db.sku) x $billedHours h"; Usd = [math]::Round($cost, 4) }
    }
    foreach ($app in @($Usage.containerApps | Where-Object { $_ })) {
        $seconds = [double]$app.activeMinutes * 60.0
        $cost = [double]$app.replicas * $seconds *
            ([double]$app.vcpu * $Prices.containerApps.vcpuPerSecond + [double]$app.memoryGiB * $Prices.containerApps.memoryGiBPerSecond)
        $total += $cost
        $lines += [pscustomobject]@{ Item = "container app $($app.name) ($($app.replicas) x $($app.activeMinutes) min)"; Usd = [math]::Round($cost, 4) }
    }
    if ([double]$Usage.environmentHours -gt 0) {
        $cost = [math]::Ceiling([double]$Usage.environmentHours) * $Prices.containerApps.environmentPerHour
        $total += $cost
        # A Consumption-only environment has no environment fee (price 0): no zero line then.
        if ($cost -gt 0) { $lines += [pscustomobject]@{ Item = 'container apps environment'; Usd = [math]::Round($cost, 4) } }
    }
    # Key Vault (stage 2 only): operations are the only charge on Standard with software keys (CLD-017).
    $kvOps = 0
    if ($Usage.PSObject.Properties['keyVaultOperations']) { $kvOps = [double]$Usage.keyVaultOperations }
    if ($kvOps -gt 0) {
        if (-not $Prices.PSObject.Properties['keyVault']) { throw 'No Key Vault price in prices.json.' }
        $cost = $kvOps / 10000.0 * $Prices.keyVault.operationsPer10000
        $total += $cost
        $lines += [pscustomobject]@{ Item = "key vault ($([int]$kvOps) operations, no monthly key fee)"; Usd = [math]::Round($cost, 4) }
    }
    # Azure Container Registry Basic (developer environments only, CLD-056): billed per day, so the caller says how
    # many days to count (a started day counts as a whole one in the estimate of a period).
    $regDays = 0.0
    if ($Usage.PSObject.Properties['containerRegistryDays']) { $regDays = [double]$Usage.containerRegistryDays }
    if ($regDays -gt 0) {
        if (-not $Prices.PSObject.Properties['containerRegistry']) { throw 'No container registry price in prices.json.' }
        $cost = $regDays * $Prices.containerRegistry.basicPerDay
        $total += $cost
        $lines += [pscustomobject]@{ Item = "container registry Basic ($([math]::Round($regDays, 3)) day)"; Usd = [math]::Round($cost, 4) }
    }
    # Service Bus Standard (opt-in, CLD-067): the base charge per started hour; operations stay inside the included ones.
    $sbHours = 0.0
    if ($Usage.PSObject.Properties['serviceBusHours']) { $sbHours = [double]$Usage.serviceBusHours }
    if ($sbHours -gt 0) {
        if (-not $Prices.PSObject.Properties['serviceBus']) { throw 'No Service Bus price in prices.json.' }
        $billed = [math]::Ceiling($sbHours)
        $cost = $billed * $Prices.serviceBus.standardBasePerHour
        $total += $cost
        $lines += [pscustomobject]@{ Item = "service bus Standard x $billed h"; Usd = [math]::Round($cost, 4) }
    }
    $runnerMin = [int]$Usage.runnerMinutes
    return [pscustomobject]@{
        Lines         = $lines
        AzureUsd      = [math]::Round($total, 4)
        RunnerMinutes = $runnerMin
        RunnerUsd     = [math]::Round($runnerMin * $Prices.runnerPerMinute, 4)
        DatabaseCount = @($Usage.databases | Where-Object { $_ }).Count
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    $prices = Get-Content $PricesFile -Raw | ConvertFrom-Json
    if ($UsageFile) { $usage = Get-Content $UsageFile -Raw | ConvertFrom-Json }
    else { $usage = New-StandardUsage -Tier $Tier -Groups $Groups -GroupSku $GroupSku -Stage2 ([bool]$Stage2) -SystemMinutes $SystemMinutes -SystemSku $SystemSku }
    if ($RunnerMinutes -gt 0) { $usage.runnerMinutes = $RunnerMinutes }
    $e = Get-RunCostEstimate -Usage $usage -Prices $prices
    $e.Lines | Format-Table -AutoSize | Out-Host
    Write-Host ("Azure estimate: {0:N4} USD (budget {1:N2} USD). Runner minutes: {2} (about {3:N2} USD at list price, reported separately)." -f $e.AzureUsd, $BudgetUsd, $e.RunnerMinutes, $e.RunnerUsd)
    if ($e.DatabaseCount -gt 6) { Write-Host "::error::$($e.DatabaseCount) databases: the rule allows at most 6 per run."; exit 1 }
    if ($e.AzureUsd -gt $BudgetUsd) { Write-Host "::error::Estimate above the budget."; exit 1 }
    exit 0
}
