# Azure tier of the signal broker (CLD-070, CLD-071), with your OWN `az login`: creates a short-lived developer
# environment, runs the tests, and ALWAYS drops it again (also after a failure or Ctrl+C in a step), then verifies
# that nothing is left. Nothing runs in a GitHub workflow.
#
#   .\eng\azure\Invoke-AzureTier.ps1 -Tier broker -Location <region>                # fast subset + broker tests
#   .\eng\azure\Invoke-AzureTier.ps1 -Tier broker -Location <region> -WithSample    # ... + the sample with the broker is ready
#   .\eng\azure\Invoke-AzureTier.ps1 -Tier broker -Location <region> -SystemTests -BudgetUsd 1.60   # ... + system scenarios
#   add -Yes to skip the confirmation, -DryRun to print every step and az command (nothing is created)
#
# The test steps run one after the other; a deployed sample server (-WithSample) uses its own namespace, never the
# tests' one (the Service Bus tests need exclusive use of the leader session).
# broker: Start-AzureEnv.ps1 -Profile database -Databases 1 -Sku S2 -WithServiceBus, then eng/test-azure-fast.ps1 -Tier
#   broker with MCPTASKS_SQLSERVER_CONNECTION (db1) and MCPTASKS_SERVICEBUS_NAMESPACE: the fast subset against Azure SQL,
#   the SQL Server broker tests against the real Service Bus (Broker=Real) and the Service Bus broker tests.
#   -WithSample: profile hosting instead (the sample server on SQL Server with the broker on; Start waits until
#   /health/ready answers 200). -SystemTests (implies -WithSample): also tests/McpTasks.SystemTests (Category=System)
#   against the sample with the CLD-025 variables.
# Then always Stop-AzureEnv.ps1 -Name <environment> -Yes (delete the group, purge the vault, delete the deployment
# record, verify clean). The exit code is 0 only when the tests passed AND nothing is left.
#
# Cost guard: the plan's list-price estimate of one run must not exceed -BudgetUsd (default 1.00), or nothing is created.
# The values handed to the tests are not secrets except the SQL connection string, which is read from the gitignored
# secrets file into the process environment only and restored afterwards; nothing secret is printed.

[CmdletBinding()]
param(
    # broker (checked below: no ValidateSet, because the dot-sourced cost script has its own $Tier).
    [Parameter(Mandatory)][string]$Tier,
    [string]$Location = $env:MCPTASKS_AZURE_LOCATION,
    [string]$Subscription = '',
    [string]$Name = '',
    [string]$Image = $env:MCPTASKS_SAMPLE_IMAGE,
    [string]$DataPrincipalId = '',
    [switch]$WithSample,
    [switch]$SystemTests,
    # A fresh data role can take minutes to reach the data plane (verify): wait before the first test.
    [ValidateRange(0, 1800)][int]$RoleWaitSeconds = 120,
    [double]$BudgetUsd = 1.00,
    [switch]$Yes,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
if ($Tier -cne 'broker') { throw "Invalid -Tier '$Tier': broker." }
$savedTier = $Tier; $savedBudget = $BudgetUsd
. "$PSScriptRoot/AzureEnvCommon.ps1"   # dot-sources Get-RunCostEstimate.ps1, whose param block resets $Tier and $BudgetUsd
$Tier = $savedTier; $BudgetUsd = $savedBudget

$def = Get-TierDefinition -Tier $Tier -WithSample:$WithSample -SystemTests:$SystemTests
if (-not $Name) { $Name = New-TierEnvName -Tier $Tier }
Assert-EnvName $Name
$Location = Resolve-EnvLocation $Location
$cost = Get-TierCost -Definition $def -Prices (Get-EnvPrices)
Write-Host "== tier ${Tier}: environment $Name ($($def.Profile), $($def.Databases) x $($def.Sku)$(if ($def.ServiceBus) { ', Service Bus' }))"
Write-Host ('ESTIMATED COST of one run: {0:N4} USD for {1} h (list prices of prices.json, an estimate, not a bill); budget {2:N2} USD' -f $cost.PeriodUsd, $def.RunHours, $BudgetUsd)
foreach ($l in $cost.Lines) { Write-Host ('  {0,-45} {1,8:N4} USD' -f $l.Item, $l.Usd) }
if ($cost.PeriodUsd -gt $BudgetUsd) { throw "The estimate is above the budget ($BudgetUsd USD). Nothing was created. Raise -BudgetUsd deliberately to run it." }

$psExe = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$startArgs = @{
    Name = $Name; Profile = $def.Profile; Databases = $def.Databases; Sku = $def.Sku; Location = $Location
    ExpiresHours = $def.ExpiresHours; WithServiceBus = $def.ServiceBus
    Yes = [bool]$Yes; DryRun = [bool]$DryRun
}
if ($Subscription) { $startArgs.Subscription = $Subscription }
if ($DataPrincipalId) { $startArgs.DataPrincipalId = $DataPrincipalId }
if ($def.Profile -eq 'hosting' -and $Image) { $startArgs.Image = $Image }

$testsFailed = $false
$started = $false
$script:downExit = 0
$envVarNames = @('MCPTASKS_SERVICEBUS_NAMESPACE','MCPTASKS_SQLSERVER_CONNECTION',
    'MCPTASKS_SYSTEM_TARGET', 'MCPTASKS_AZURE_RESOURCE_GROUP', 'MCPTASKS_AZURE_APP_NAME', 'MCPTASKS_AZURE_BASE_URL')
$saved = Save-EnvVars $envVarNames
try {
    Write-Host '== 1. create the environment (Start-AzureEnv.ps1)'
    $started = $true   # from here on, whatever Start created is dropped in finally
    $global:LASTEXITCODE = 0
    & "$PSScriptRoot/Start-AzureEnv.ps1" @startArgs
    if ($LASTEXITCODE -ne 0) { throw "Start-AzureEnv.ps1 failed or was cancelled (exit code $LASTEXITCODE)." }

    if ($DryRun) {
        Write-Host "[dry-run] wait $RoleWaitSeconds s for the data roles to reach the data plane"
        Write-Host "[dry-run] read the secrets file and set: $(@((Get-TierTestEnvNames -Tier $Tier -SystemTests:$SystemTests)) -join ', ') (values never printed)"
        Write-Host "[dry-run] $psExe -NoProfile -File eng/test-azure-fast.ps1 -Tier $Tier"
        if ($SystemTests) { Write-Host '[dry-run] dotnet test --project tests/McpTasks.SystemTests --filter-trait "Category=System" (MCPTASKS_SYSTEM_TARGET=azure and the CLD-025 variables)' }
    }
    else {
        if ($RoleWaitSeconds -gt 0) { Write-Host "== 2. wait $RoleWaitSeconds s for the new data roles (they can take minutes to apply)"; Start-Sleep -Seconds $RoleWaitSeconds }
        $secrets = Get-Content -Raw -LiteralPath (Get-EnvSecretsPath -Name $Name) | ConvertFrom-Json
        $env2 = Get-TierTestEnv -Tier $Tier -Secrets $secrets
        $secrets = $null
        Write-Host "== 3. tests: eng/test-azure-fast.ps1 -Tier $Tier (variables: $(@($env2.Tests.Keys) -join ', '))"
        foreach ($k in $env2.Tests.Keys) { [Environment]::SetEnvironmentVariable($k, $env2.Tests[$k], 'Process') }
        & $psExe -NoProfile -File (Join-Path $repoRoot 'eng/test-azure-fast.ps1') -Tier $Tier
        if ($LASTEXITCODE -ne 0) { $testsFailed = $true; Write-Host "ERROR: the $Tier tests failed (exit code $LASTEXITCODE)." }
        if ($SystemTests) {
            Write-Host "== 4. system scenarios against the sample server with the broker (variables: $(@($env2.System.Keys) -join ', '))"
            foreach ($k in $env2.System.Keys) { [Environment]::SetEnvironmentVariable($k, $env2.System[$k], 'Process') }
            Push-Location $repoRoot
            try { & dotnet test --project tests/McpTasks.SystemTests --filter-trait 'Category=System' | Out-Host } finally { Pop-Location }
            if ($LASTEXITCODE -ne 0) { $testsFailed = $true; Write-Host "ERROR: the system scenarios failed (exit code $LASTEXITCODE)." }
        }
        $env2 = $null
    }
}
catch {
    $testsFailed = $true
    Write-Host "ERROR: $($_.Exception.Message)"
}
finally {
    Restore-EnvVars $saved
    if ($started) {
        Write-Host "== teardown: Stop-AzureEnv.ps1 -Name $Name -Yes (always)"
        $global:LASTEXITCODE = 0
        & "$PSScriptRoot/Stop-AzureEnv.ps1" -Name $Name -Yes -DryRun:$DryRun
        $script:downExit = $LASTEXITCODE
    }
}
if ($script:downExit -ne 0) {
    Write-Host "ERROR: the teardown of $Name did not finish clean. Finish it by hand: .\eng\azure\Stop-AzureEnv.ps1 -Name $Name"
    exit 1
}
if ($testsFailed) { Write-Host "Tier $Tier FAILED. The environment was dropped and nothing is left."; exit 1 }
Write-Host "Tier $Tier $(if ($DryRun) { 'dry run done' } else { 'passed. The environment was dropped and nothing is left.' })"
exit 0
