# Azure parity run (CLD-074): the SAME three test stages for both setups, with your OWN `az login`, on a short-lived
# developer environment that is ALWAYS dropped again (also after a failure or Ctrl+C), then verified empty.
#
#   .\eng\azure\Invoke-AzureParity.ps1 -Tier sqlserver -Location <region>    # setup A: Azure SQL, polling (no broker)
#   .\eng\azure\Invoke-AzureParity.ps1 -Tier broker    -Location <region>    # setup B: Azure SQL + the Service Bus broker
#   add -Yes to skip the confirmation, -DryRun to print every step and az command (nothing is created)
#
# Environment: Start-AzureEnv.ps1 -Profile hosting -Databases 5 -Sku S2 (db1 = fast, db2..db5 = the full groups g1..g4,
# plus `app` for the sample server = 6 databases); broker adds -WithServiceBus (the tests' namespace with the numbered
# queue pairs, and the sample server's own namespace: the sample runs with the broker on). Start waits until the sample
# answers /health/ready with 200.
# Stages, identical in both setups, one after the other; the run stops at the first failed stage:
#   1. fast      eng/test-azure-fast.ps1 -Tier <tier> on db1 (broker: also Broker=Real and the Service Bus tests)
#   2. full      eng/azure/Invoke-AzureFullGroup.ps1 -GroupName gN -NoBuild on db(N+1), the groups in parallel (like the
#                azure-full jobs of the CI), each in its own process with its own log
#   3. inspector eng/inspector-e2e/Start-InspectorEnv.ps1 -Mode auto -Target azure -AzureEnv <environment> (with the
#                failure scenario "restart") against the sample server
# broker: every test process gets MCPTASKS_SERVICEBUS_NAMESPACE (the TESTS namespace, never the sample server's) and a
# disjoint set MCPTASKS_SERVICEBUS_QUEUE_PAIRS (fast 1-4, g1 5-7, g2 8-10, g3 11-13, g4 14-16; Get-ParityQueuePairs).
# sqlserver: both variables are removed from the test processes, so a value in your shell cannot switch on the broker.
# Then always Stop-AzureEnv.ps1 -Name <environment> -Yes (delete the group, purge the vault, delete the deployment record,
# verify clean). The exit code is 0 only when every stage passed AND nothing is left.
#
# Logs and the summary go to TestResults/azure-parity/<environment>-<time>/ (gitignored): fast.log, full-gN.log (+ .err),
# inspector.log, summary.txt; the inspector's own report stays in eng/inspector-e2e/reports/<time>/ (named in the summary).
# Cost guard: the list-price estimate of one run (3 started hours) must not exceed -BudgetUsd (default 3.00), or nothing
# is created. No secret is printed: the connection strings go from the gitignored secrets file into the environment of
# the test processes only.

[CmdletBinding()]
param(
    # sqlserver | broker (checked below: no ValidateSet, because the dot-sourced cost script has its own $Tier).
    [Parameter(Mandatory)][string]$Tier,
    [string]$Location = $env:MCPTASKS_AZURE_LOCATION,
    [string]$Subscription = '',
    [string]$Name = '',
    [string]$Image = $env:MCPTASKS_SAMPLE_IMAGE,
    [string]$DataPrincipalId = '',
    # broker: a fresh data role can take minutes to reach the data plane (verify): wait before the first test.
    [ValidateRange(0, 1800)][int]$RoleWaitSeconds = 120,
    # The full stage is stopped (and fails) after this long, so that a hanging test cannot run past the estimate.
    [ValidateRange(10, 150)][int]$FullTimeoutMinutes = 90,
    [double]$BudgetUsd = 3.00,
    [switch]$Yes,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
if ($Tier -cne 'sqlserver' -and $Tier -cne 'broker') { throw "Invalid -Tier '$Tier': sqlserver or broker." }
$savedTier = $Tier; $savedBudget = $BudgetUsd
. "$PSScriptRoot/AzureEnvCommon.ps1"   # dot-sources Get-RunCostEstimate.ps1, whose param block resets $Tier and $BudgetUsd
$Tier = $savedTier; $BudgetUsd = $savedBudget

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$psExe = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
# (not $groups: the dot-sourced cost script declares [int]$Groups, and variable names ignore case)
$groupNames = @((Get-Content -Raw -LiteralPath (Join-Path $repoRoot $script:ParityGroupsFile) | ConvertFrom-Json).groups | ForEach-Object { [string]$_.name })
$def = Get-ParityDefinition -Tier $Tier -Groups $groupNames
if (-not $Name) { $Name = New-ParityEnvName -Tier $Tier }
Assert-EnvName $Name
$Location = Resolve-EnvLocation $Location
$pairs = if ($def.ServiceBus) { Get-ParityQueuePairs -Groups $groupNames } else { $null }
$cost = Get-ParityCost -Definition $def -Prices (Get-EnvPrices)

Write-Host "== parity run, setup ${Tier}: environment $Name (hosting, $($def.Databases) test databases + app, $($def.Sku) each$(if ($def.ServiceBus) { ', Service Bus: the tests'' namespace and the sample server''s own' } else { ', no Service Bus: polling' }))"
Write-Host ('ESTIMATED COST of one run: {0:N4} USD for {1} started hours (list prices of prices.json, an estimate, not a bill); budget {2:N2} USD' -f $cost.PeriodUsd, $def.RunHours, $BudgetUsd)
foreach ($l in $cost.Lines) { Write-Host ('  {0,-45} {1,8:N4} USD' -f $l.Item, $l.Usd) }
if ($cost.PeriodUsd -gt $BudgetUsd) { throw "The estimate is above the budget ($BudgetUsd USD). Nothing was created. Raise -BudgetUsd deliberately to run it." }
Write-Host 'Stages (stop at the first failure; the environment is always dropped):'
Write-Host "  1. fast      eng/test-azure-fast.ps1 -Tier $Tier on db1$(if ($pairs) { "  (queue pairs $($pairs['fast']))" })"
for ($i = 0; $i -lt $groupNames.Count; $i++) {
    Write-Host "  2. full      Invoke-AzureFullGroup.ps1 -GroupName $($groupNames[$i]) on db$($i + 2), in parallel$(if ($pairs) { "  (queue pairs $($pairs[$groupNames[$i]]))" })"
}
Write-Host "  3. inspector eng/inspector-e2e/Start-InspectorEnv.ps1 -Mode auto -Target azure -AzureEnv $Name (sample server $(if ($def.ServiceBus) { 'with the broker on' } else { 'polling' }))"

# The inspector stage needs Node and its installed packages: check before anything is created.
$inspectorDir = Join-Path $repoRoot 'eng/inspector-e2e'
$problems = @()
if (-not (Get-Command node -ErrorAction SilentlyContinue)) { $problems += 'Node.js is not on the PATH (the inspector stage needs it).' }
if (-not (Test-Path -LiteralPath (Join-Path $inspectorDir 'node_modules'))) { $problems += 'The inspector tools are not installed: run eng/inspector-e2e/Install-InspectorE2E.ps1 once.' }
foreach ($p in $problems) { Write-Host "$(if ($DryRun) { 'WARNING' } else { 'ERROR' }): $p" }
if ($problems.Count -gt 0 -and -not $DryRun) { throw 'Prerequisites of the inspector stage not met. Nothing was created.' }

$startArgs = @{
    Name = $Name; Profile = $def.Profile; Databases = $def.Databases; Sku = $def.Sku; Location = $Location
    ExpiresHours = $def.ExpiresHours; WithServiceBus = $def.ServiceBus
    WithMonitoring = $def.Monitoring
    Yes = [bool]$Yes; DryRun = [bool]$DryRun
}
if ($Subscription) { $startArgs.Subscription = $Subscription }
if ($DataPrincipalId) { $startArgs.DataPrincipalId = $DataPrincipalId }
if ($Image) { $startArgs.Image = $Image }

$logDir = Join-Path $repoRoot ("TestResults/azure-parity/$Name-" + (Get-Date).ToString('yyyyMMdd-HHmmss'))
$stages = @()
foreach ($s in 'fast', 'full', 'inspector') { $stages += [pscustomobject]@{ Name = $s; Status = $(if ($DryRun) { 'dry-run' } else { 'skipped' }); Counts = $null; Seconds = 0; Logs = @() } }
$failed = $false
$started = $false
$script:downExit = 0
$groupProcs = @()
$envVarNames = @('MCPTASKS_SQLSERVER_CONNECTION', 'MCPTASKS_SERVICEBUS_NAMESPACE', 'MCPTASKS_SERVICEBUS_QUEUE_PAIRS')
$saved = Save-EnvVars $envVarNames

function Set-StageEnv($Vars) { foreach ($k in $Vars.Keys) { [Environment]::SetEnvironmentVariable($k, $Vars[$k], 'Process') } }
function Clear-StageEnv { foreach ($k in $envVarNames) { [Environment]::SetEnvironmentVariable($k, $null, 'Process') } }

# Runs a script in its own PowerShell process; output to the console and to the log. Returns the exit code.
function Invoke-LoggedScript([string]$Log, [string[]]$Arguments) {
    $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try {
        & $psExe -NoProfile -ExecutionPolicy Bypass -File @Arguments 2>&1 | ForEach-Object { "$_" } | Tee-Object -FilePath $Log | Out-Host
        return $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $prev }
}

try {
    Write-Host '== create the environment (Start-AzureEnv.ps1)'
    $started = $true   # from here on, whatever Start created is dropped in finally
    $global:LASTEXITCODE = 0
    & "$PSScriptRoot/Start-AzureEnv.ps1" @startArgs
    if ($LASTEXITCODE -ne 0) { throw "Start-AzureEnv.ps1 failed or was cancelled (exit code $LASTEXITCODE)." }

    if ($DryRun) {
        if ($def.RoleWait) { Write-Host "[dry-run] wait $RoleWaitSeconds s for the data roles to reach the data plane" }
        Write-Host "[dry-run] logs: $logDir"
        Write-Host "[dry-run] == stage 1 fast: set MCPTASKS_SQLSERVER_CONNECTION (db1)$(if ($pairs) { ", MCPTASKS_SERVICEBUS_NAMESPACE (tests' namespace), MCPTASKS_SERVICEBUS_QUEUE_PAIRS=$($pairs['fast'])" } else { '; remove MCPTASKS_SERVICEBUS_NAMESPACE and MCPTASKS_SERVICEBUS_QUEUE_PAIRS' }) (values never printed)"
        Write-Host "[dry-run] $psExe -NoProfile -File eng/test-azure-fast.ps1 -Tier $Tier  > fast.log"
        for ($i = 0; $i -lt $groupNames.Count; $i++) {
            $g = $groupNames[$i]
            Write-Host "[dry-run] == stage 2 full ${g}: db$($i + 2)$(if ($pairs) { ", MCPTASKS_SERVICEBUS_QUEUE_PAIRS=$($pairs[$g])" }); $psExe -NoProfile -File eng/azure/Invoke-AzureFullGroup.ps1 -GroupName $g -NoBuild  > full-$g.log (in parallel, at most $FullTimeoutMinutes min)"
        }
        Write-Host "[dry-run] == stage 3 inspector: $psExe -NoProfile -File eng/inspector-e2e/Start-InspectorEnv.ps1 -Mode auto -Target azure -AzureEnv $Name  > inspector.log"
    }
    else {
        New-Item -ItemType Directory -Force -Path $logDir | Out-Null
        if ($def.RoleWait -and $RoleWaitSeconds -gt 0) { Write-Host "== wait $RoleWaitSeconds s for the new data roles (they can take minutes to apply)"; Start-Sleep -Seconds $RoleWaitSeconds }
        $secrets = Get-Content -Raw -LiteralPath (Get-EnvSecretsPath -Name $Name) | ConvertFrom-Json

        # ---- stage 1: fast ----
        $st = $stages[0]; $watch = [Diagnostics.Stopwatch]::StartNew()
        Write-Host "== stage 1 fast: eng/test-azure-fast.ps1 -Tier $Tier on db1"
        Set-StageEnv (Get-ParityStageEnv -Tier $Tier -Secrets $secrets -DatabaseIndex 0 -QueuePairs $(if ($pairs) { $pairs['fast'] } else { '' }))
        $log = Join-Path $logDir 'fast.log'; $st.Logs = @($log)
        $code = Invoke-LoggedScript $log @((Join-Path $repoRoot 'eng/test-azure-fast.ps1'), '-Tier', $Tier)
        Clear-StageEnv
        $st.Seconds = $watch.Elapsed.TotalSeconds; $st.Counts = Get-TestLogCounts (Get-Content -Raw -LiteralPath $log)
        $st.Status = if ($code -eq 0) { 'passed' } else { 'FAILED' }
        if ($code -ne 0) { throw "Stage fast failed (exit code $code)." }

        # ---- stage 2: full, the groups in parallel ----
        $st = $stages[1]; $watch = [Diagnostics.Stopwatch]::StartNew()
        Write-Host "== stage 2 full: groups $($groupNames -join ', ') in parallel (logs full-<group>.log)"
        $logs = @()
        for ($i = 0; $i -lt $groupNames.Count; $i++) {
            $g = $groupNames[$i]
            Set-StageEnv (Get-ParityStageEnv -Tier $Tier -Secrets $secrets -DatabaseIndex ($i + 1) -QueuePairs $(if ($pairs) { $pairs[$g] } else { '' }))
            $out = Join-Path $logDir "full-$g.log"; $logs += $out
            $p = Start-Process -FilePath $psExe -WorkingDirectory $repoRoot -NoNewWindow -PassThru `
                -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$(Join-Path $PSScriptRoot 'Invoke-AzureFullGroup.ps1')`"", '-GroupName', $g, '-NoBuild') `
                -RedirectStandardOutput $out -RedirectStandardError "$out.err"
            $null = $p.Handle   # keeps the exit code readable after the process ended (Windows PowerShell 5.1)
            $groupProcs += [pscustomobject]@{ Group = $g; Process = $p }
            Write-Host "   $g started (process $($p.Id), db$($i + 2)$(if ($pairs) { ", queue pairs $($pairs[$g])" }))"
        }
        Clear-StageEnv   # each group process already holds its own copy
        $secrets = $null
        $st.Logs = $logs
        $deadline = (Get-Date).AddMinutes($FullTimeoutMinutes)
        while (@($groupProcs | Where-Object { -not $_.Process.HasExited }).Count -gt 0) {
            if ((Get-Date) -gt $deadline) {
                foreach ($gp in @($groupProcs | Where-Object { -not $_.Process.HasExited })) { Write-Host "ERROR: $($gp.Group) still runs after $FullTimeoutMinutes min: stopped."; Stop-Process -Id $gp.Process.Id -Force -ErrorAction SilentlyContinue }
                break
            }
            Start-Sleep -Seconds 15   # short sleeps keep Ctrl+C responsive
        }
        $bad = @()
        $all = ''
        foreach ($gp in $groupProcs) {
            $gp.Process.WaitForExit()
            $text = Get-Content -Raw -LiteralPath (Join-Path $logDir "full-$($gp.Group).log") -ErrorAction SilentlyContinue
            $all += "$text`n"
            $c = Get-TestLogCounts $text
            Write-Host ("   {0}: exit {1}, total {2}, failed {3}" -f $gp.Group, $gp.Process.ExitCode, $c.Total, $c.Failed)
            if ($gp.Process.ExitCode -ne 0) { $bad += $gp.Group }
        }
        $groupProcs = @()
        $st.Seconds = $watch.Elapsed.TotalSeconds; $st.Counts = Get-TestLogCounts $all
        $st.Status = if ($bad.Count -eq 0) { 'passed' } else { 'FAILED' }
        if ($bad.Count -gt 0) { throw "Stage full failed (groups $($bad -join ', '))." }

        # ---- stage 3: inspector ----
        $st = $stages[2]; $watch = [Diagnostics.Stopwatch]::StartNew()
        Write-Host "== stage 3 inspector: Start-InspectorEnv.ps1 -Mode auto -Target azure -AzureEnv $Name (with the failure scenario)"
        $reportsDir = Join-Path $inspectorDir 'reports'
        $before = @(if (Test-Path -LiteralPath $reportsDir) { Get-ChildItem -LiteralPath $reportsDir -Directory | ForEach-Object { $_.Name } })
        $log = Join-Path $logDir 'inspector.log'
        $code = Invoke-LoggedScript $log @((Join-Path $inspectorDir 'Start-InspectorEnv.ps1'), '-Mode', 'auto', '-Target', 'azure', '-AzureEnv', $Name)
        $st.Logs = @($log)
        $report = @(if (Test-Path -LiteralPath $reportsDir) { Get-ChildItem -LiteralPath $reportsDir -Directory | Where-Object { $before -notcontains $_.Name } | Sort-Object Name })
        if ($report.Count -gt 0) {
            $rj = Join-Path $report[-1].FullName 'results.json'
            $st.Logs += (Join-Path $report[-1].FullName 'report.html')
            if (Test-Path -LiteralPath $rj) {
                $r = Get-Content -Raw -LiteralPath $rj | ConvertFrom-Json
                $st.Counts = [pscustomobject]@{ Passed = $r.passed; Failed = $r.failed }
            }
        }
        $st.Seconds = $watch.Elapsed.TotalSeconds
        $st.Status = if ($code -eq 0) { 'passed' } else { 'FAILED' }
        if ($code -ne 0) { throw "Stage inspector failed (exit code $code)." }
    }
}
catch {
    $failed = $true
    Write-Host "ERROR: $($_.Exception.Message)"
}
finally {
    foreach ($gp in @($groupProcs | Where-Object { -not $_.Process.HasExited })) {
        Write-Host "stopping $($gp.Group) (process $($gp.Process.Id)) before the teardown"
        Stop-Process -Id $gp.Process.Id -Force -ErrorAction SilentlyContinue
    }
    Restore-EnvVars $saved
    if ($started) {
        Write-Host "== teardown: Stop-AzureEnv.ps1 -Name $Name -Yes (always)"
        $global:LASTEXITCODE = 0
        & "$PSScriptRoot/Stop-AzureEnv.ps1" -Name $Name -Yes -DryRun:$DryRun
        $script:downExit = $LASTEXITCODE
    }
    $teardown = if (-not $started) { 'nothing was created' } elseif ($DryRun) { 'dry run' } elseif ($script:downExit -eq 0) { 'done, verified clean' } else { "NOT CLEAN (exit $($script:downExit)): finish it with .\eng\azure\Stop-AzureEnv.ps1 -Name $Name" }
    $summary = Format-ParitySummary -Tier $Tier -Name $Name -Stages $stages -Teardown $teardown -LogDir $(if ($DryRun) { "$logDir (not written in a dry run)" } else { $logDir })
    $summary | ForEach-Object { Write-Host $_ }
    if (-not $DryRun -and (Test-Path -LiteralPath $logDir)) { [IO.File]::WriteAllLines((Join-Path $logDir 'summary.txt'), [string[]]$summary) }
}
if ($script:downExit -ne 0) {
    Write-Host "ERROR: the teardown of $Name did not finish clean. Finish it by hand: .\eng\azure\Stop-AzureEnv.ps1 -Name $Name"
    exit 1
}
if ($failed) { Write-Host "Parity run $Tier FAILED. The environment was dropped and nothing is left."; exit 1 }
Write-Host "Parity run $Tier $(if ($DryRun) { 'dry run done' } else { 'passed. The environment was dropped and nothing is left.' })"
exit 0
