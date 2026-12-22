# Unattended load measurement of polling mode and broker mode on Azure (CLD-081 to CLD-083), with your OWN `az login`.
# Creates ONE short-lived developer environment (hosting profile: sample server on SQL Server, one S2 database, its own
# Service Bus namespace, 4 replicas), runs each cell once, collects the data, and ALWAYS drops the environment again
# (also after an error or Ctrl+C), then verifies that nothing is left. Nothing runs in a GitHub workflow.
#
#   .\eng\azure\Invoke-AzureLoadMeasure.ps1 -Location <region> -Yes                       # all eight cells
#   .\eng\azure\Invoke-AzureLoadMeasure.ps1 -Location <region> -Cells polling:50,broker:50 -Yes
#   .\eng\azure\Invoke-AzureLoadMeasure.ps1 -Location <region> -DryRun                    # prints the plan, creates nothing
#
# Cells: <polling|broker>:<idle|2|10|50|100>[@<replicas 1..10>] (default -Replicas), e.g. broker:idle@8. After every switch of
# mode or replica count (a new revision) the run waits until the instance table shows exactly the expected instances alive
# (cap 10 min, then it stops: a measurement with old instances alive is invalid), then 20 s. idle = no load for -IdleSeconds; a number = tasks per second for -Seconds
# (180) from eng/azure/Measure-LoadClient.py (needs Python 3 on this machine): 10 % cancels, 10 % answers, tasks of 2 to
# 5 s. The mode is switched by setting or removing ServiceBus__Namespace on the app (a new revision; the replica count is
# held at -Replicas, default 4, the only setting changed from the defaults).
#
# Safety: refuses to start without -Yes (except -DryRun); writes the cost ledger entry BEFORE it creates anything;
# stops starting cells when the time cap (-MaxMinutes) or the spend cap (-MaxUsd, list-price estimate) would be
# exceeded; stops a loaded cell at once when more than 20 % of its tasks are in error or the database stays at 95 % of
# its tier; the teardown is in `finally`. Exit code 0 only when every requested cell ran and nothing is left.
# Results go to -OutDir (default TestResults/azure-load-measure/<environment>-<time>, gitignored): results.md, results.json
# and the raw files. No credential is printed or written there; the connection string is read from the gitignored secrets
# file into this process only.

[CmdletBinding()]
param(
    [string]$Cells = 'all',
    [string]$Location = $env:MCPTASKS_AZURE_LOCATION,
    [string]$Subscription = '',
    [string]$Name = '',
    [string]$Image = $env:MCPTASKS_SAMPLE_IMAGE,
    [string]$DataPrincipalId = '',
    [ValidateRange(30, 3600)][int]$Seconds = 180,
    [ValidateRange(30, 3600)][int]$IdleSeconds = 180,
    [ValidateRange(1, 10)][int]$Replicas = 4,
    [ValidateRange(0.5, 1000)][double]$MaxUsd = 3.00,
    [ValidateRange(20, 600)][double]$MaxMinutes = 120,
    [ValidateRange(0, 1800)][int]$RoleWaitSeconds = 120,
    [ValidateRange(0, 1800)][int]$CollectWaitSeconds = 300,
    [string]$OutDir = '',
    [string]$LedgerPath = '',
    [switch]$Yes,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/AzureEnvCommon.ps1"
. "$PSScriptRoot/LoadMeasureCommon.ps1"
$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent

# ---- steps that talk to Azure, the database and the client (the self-test drives Invoke-LoadMeasureRun with fakes) ----

function Get-LoadPython {
    return Find-WorkingPython
}

function Invoke-LoadQuery([string]$ConnectionString, [string]$Query) {
    $type = Get-SqlClientConnectionType
    if (-not $type) { throw 'System.Data.SqlClient is not available in this PowerShell.' }
    $cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
    try {
        $cn.Open()
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $Query; $cmd.CommandTimeout = 60
        $rd = $cmd.ExecuteReader(); $rows = @()
        while ($rd.Read()) { $o = [ordered]@{}; for ($i = 0; $i -lt $rd.FieldCount; $i++) { $o[$rd.GetName($i)] = $(if ($rd.IsDBNull($i)) { $null } else { $rd.GetValue($i) }) }; $rows += [pscustomobject]$o }
        $rd.Dispose()
        return $rows
    }
    catch {
        $ex = $_.Exception; while ($ex.InnerException -and $ex.GetType().Name -ne 'SqlException') { $ex = $ex.InnerException }
        throw ($ex.Message.Replace((Get-ConnectionStringPassword $ConnectionString), '***'))
    }
    finally { $cn.Dispose() }
}

$script:StatsQuery = @'
SELECT CONVERT(varchar(34), qs.query_hash, 1) AS [key], SUM(qs.execution_count) AS executions, SUM(qs.total_worker_time) AS cpuUs,
       MAX(SUBSTRING(st.text, qs.statement_start_offset / 2 + 1, 120)) AS [text]
FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
WHERE st.text NOT LIKE '%dm_exec_query_stats%' GROUP BY qs.query_hash
'@
$script:LatestQuery = 'SELECT TOP 1 avg_cpu_percent, avg_data_io_percent, avg_log_write_percent FROM sys.dm_db_resource_stats ORDER BY end_time DESC'

function Get-LoadMetric {
    param([string]$ResourceId, [string]$Metric, [datetime]$From, [datetime]$To, [string]$Filter = '', [string[]]$Aggregations = @('Average', 'Maximum', 'Total'), [string]$File)
    $a = @('monitor', 'metrics', 'list', '--resource', $ResourceId, '--metric', $Metric, '--start-time', $From.ToString('o'), '--end-time', $To.ToString('o'),
        '--interval', 'PT1M', '--aggregation') + $Aggregations + @('--output', 'json', '--only-show-errors')
    if ($Filter) { $a += @('--filter', $Filter) }
    $r = Invoke-AzProbe -Arguments $a
    if ($r.Exit -ne 0 -or -not $r.Output) {
        $err = ("$($r.Output)" -replace '\s+', ' ').Trim(); if ($err.Length -gt 200) { $err = $err.Substring(0, 200) }
        Write-Warning "metric query failed ($Metric on $(($ResourceId -split '/')[-1]), exit $($r.Exit)): $err"
        return $null
    }
    [IO.File]::WriteAllText($File, $r.Output, (New-Object Text.UTF8Encoding($false)))
    return ($r.Output | ConvertFrom-Json)
}

# ---- plan ------------------------------------------------------------------------------------------------------------

if (-not $DryRun -and -not $Yes) { throw 'Refusing to start without -Yes: this creates billable Azure resources for about an hour or more. Read the plan with -DryRun, then add -Yes.' }
$cellList = ConvertTo-LoadCells -List $Cells -Seconds $Seconds -IdleSeconds $IdleSeconds -DefaultReplicas $Replicas
$costReplicas = [int](@($cellList | ForEach-Object { $_.Replicas }) + $Replicas | Measure-Object -Maximum).Maximum
$switches = Get-LoadSwitchCount -Cells $cellList -InitialReplicas $Replicas
if (-not $Name) { $Name = New-TierEnvName -Tier 'load' }
Assert-EnvName $Name
$Location = Resolve-EnvLocation $Location
$prices = Get-EnvPrices
# a cell of 50 or more tasks/s ran 406 s for a 180 s plan (the tasks finish after the last start): allow 240 s more
$plannedMinutes = 25 + 15 + (($cellList | ForEach-Object { $_.Seconds + 120 + $(if ($_.TasksPerSecond -ge 50) { 240 } else { 0 }) } | Measure-Object -Sum).Sum / 60.0) + 6 * $switches   # 6 minutes per change of mode or replica count (new revision, drain of the old one, settle)
$cost = Get-LoadMeasureCost -Prices $prices -Replicas $costReplicas -Hours ([math]::Ceiling($MaxMinutes / 60.0))
Write-Host "== load measurement: environment $Name (hosting, 1 x S2, Service Bus, $Replicas replicas), $($cellList.Count) cell(s): $(($cellList | ForEach-Object { $_.Name }) -join ', ')"
Write-Host ('PLANNED TIME about {0:N0} min (cap {1:N0} min). ESTIMATED COST if the cap is used: {2:N2} USD for {3:N0} started hour(s) (list prices of prices.json, an estimate, not a bill); spend cap {4:N2} USD' -f $plannedMinutes, $MaxMinutes, $cost.PeriodUsd, [math]::Ceiling($MaxMinutes / 60.0), $MaxUsd)
foreach ($l in $cost.Lines) { Write-Host ('  {0,-45} {1,8:N4} USD' -f $l.Item, $l.Usd) }
if ($cost.PeriodUsd -gt $MaxUsd) { throw "The estimate for the time cap is above the spend cap ($MaxUsd USD). Nothing was created. Lower -MaxMinutes or raise -MaxUsd deliberately." }
if ($plannedMinutes -gt $MaxMinutes) { throw ('The cells need about {0:N0} min, above the time cap of {1:N0} min. Nothing was created. Pick fewer cells or raise -MaxMinutes.' -f $plannedMinutes, $MaxMinutes) }
if (-not $DryRun -and ($cellList | Where-Object { -not $_.Idle }) -and -not (Get-LoadPython)) { throw 'Python 3 is not on the PATH (python3 or python). The load client needs it. Nothing was created.' }
if (-not $LedgerPath) { $LedgerPath = Join-Path $repoRoot 'local-scripts/azure-cost-ledger.json' }
$stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')
if (-not $OutDir) { $OutDir = Join-Path $repoRoot "TestResults/azure-load-measure/$Name-$stamp" }
$rawDir = Join-Path $OutDir 'raw'

$secretsPath = Get-EnvSecretsPath -Name $Name
$ctx = @{ Rg = (Get-RunNames (Get-EnvRunId $Name)).ResourceGroup; App = 'ca-sample'; BaseUrl = ''; AppNs = ''; Conn = ''; SqlName = ''; Sub = ''; Mode = '' }
$psExe = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
$startArgs = @{ Name = $Name; Profile = 'hosting'; Databases = 1; Sku = 'S2'; Location = $Location; ExpiresHours = [int]([math]::Ceiling($MaxMinutes / 60.0) + 1)
    WithServiceBus = $true; Yes = [bool]$Yes; DryRun = [bool]$DryRun }
if ($Subscription) { $startArgs.Subscription = $Subscription }
if ($DataPrincipalId) { $startArgs.DataPrincipalId = $DataPrincipalId }
if ($Image) { $startArgs.Image = $Image }

# Alive = active with a lease that has more than 60 s left (leases are about 90 s and renewed every 5 s); active = state
# 'active' whatever the lease. Terminating pods are not listed by `az containerapp replica list` but keep renewing their
# leases while they drain, so the instance table of the app database is the truth.
$script:InstancesQuery = "SELECT COUNT(CASE WHEN state = 'active' AND lease_expires_at > DATEADD(second, 60, SYSUTCDATETIME()) THEN 1 END) AS alive, COUNT(CASE WHEN state = 'active' THEN 1 END) AS active FROM mcptasks.instances"

function Get-LoadInstanceCounts {
    try { $r = @(Invoke-LoadQuery $ctx.Conn $script:InstancesQuery)[0]; return [pscustomobject]@{ Alive = [int]$r.alive; Active = [int]$r.active } } catch { return $null }
}

# After a revision-creating step the OLD revision's pods keep running while they drain (up to the termination grace period).
# A measurement with them alive is invalid. Polls every 15 s until alive = active = $Expected and /health/ready is 200 on
# 2 polls in a row (cap 10 min), then settles 20 s. Returns the seconds waited. Throws naming alive/active/expected at the cap.
function Wait-LoadOldReplicasGone([int]$Expected) {
    $start = [DateTime]::UtcNow; $end = $start.AddMinutes(10); $good = 0; $c = $null; $ready = $false
    while ($true) {
        $c = Get-LoadInstanceCounts
        try { $ready = ((Invoke-WebRequest -Uri "$($ctx.BaseUrl)/health/ready" -UseBasicParsing -TimeoutSec 15).StatusCode -eq 200) } catch { $ready = $false }
        if ($c -and (Test-InstancesSettled -Alive $c.Alive -Active $c.Active -Expected $Expected -Ready $ready)) { $good++ } else { $good = 0 }
        if ($good -ge 2) { break }
        if ([DateTime]::UtcNow -ge $end) {
            $a = if ($c) { "alive $($c.Alive), active $($c.Active)" } else { 'instances could not be read' }
            throw "Old instances are still running 10 minutes after the switch ($a, expected $Expected; ready: $ready). A measurement taken with old instances alive is invalid: the run stops here."
        }
        Start-Sleep -Seconds 15
    }
    $waited = [int][math]::Round(([DateTime]::UtcNow - $start).TotalSeconds)
    Write-Host "  alive = active = $Expected after $waited s; settle 20 s"
    Start-Sleep -Seconds 20
    return $waited
}

function Wait-LoadAppReady([int]$Expected = $Replicas) {
    $end = [DateTime]::UtcNow.AddSeconds(420); $ok = $false
    $lastHealth = 'not checked'; $lastCount = 'not checked'; $lastLines = 0; $lastRev = ''
    while ([DateTime]::UtcNow -lt $end) {
        $ok = $false
        try {
            $code = (Invoke-WebRequest -Uri "$($ctx.BaseUrl)/health/ready" -UseBasicParsing -TimeoutSec 15).StatusCode
            $lastHealth = "HTTP $code"; if ($code -eq 200) { $ok = $true }
        } catch { $lastHealth = "error: $($_.Exception.Message)" }
        if ($ok) {
            $rev = (Invoke-AzProbe -Arguments @('containerapp', 'show', '--name', $ctx.App, '--resource-group', $ctx.Rg, '--query', 'properties.latestRevisionName', '--output', 'tsv')).Output
            $lastRev = if ($rev -match '(?m)^([A-Za-z0-9][A-Za-z0-9._-]*)\s*$') { $Matches[1] } else { '' }
            $raw = (Invoke-AzProbe -Arguments @('containerapp', 'replica', 'list', '--name', $ctx.App, '--resource-group', $ctx.Rg, '--query', '[].name', '--output', 'tsv')).Output
            $lastLines = @("$raw" -split "`r?`n" | Where-Object { $_.Trim() }).Count
            $n = ConvertTo-ReplicaCount -Output $raw -Revision $lastRev
            $lastCount = "$n"
            if ($n -eq $Expected) { return }
            $ok = $false
        }
        Start-Sleep -Seconds 10
    }
    throw "The app did not become ready with $Expected replica(s) within 7 minutes. Last /health/ready: $lastHealth. Last replica count: $lastCount (latest revision '$lastRev'; the replica list had $lastLines output line(s))."
}

$steps = @{
    Now = { [DateTime]::UtcNow }
    Ledger = { param($Phase)
        if ($DryRun) { Write-Host "[dry-run] cost ledger: $(if ($Phase -eq 'open') { 'entry for ' + $Name + ' written BEFORE anything is created' } else { 'entry for ' + $Name + ' closed' }) in $LedgerPath"; return }
        if ($Phase -eq 'open') { Add-LoadLedgerEntry -Path $LedgerPath -Name "$Name (load measurement, hosting, S2, $Replicas replicas)" -HourlyRateUsd $cost.PerHourUsd -StartUtc ([DateTime]::UtcNow); Write-Host "Ledger entry written: $LedgerPath" }
        else { Close-LoadLedgerEntry -Path $LedgerPath -Name "$Name (load measurement, hosting, S2, $Replicas replicas)" -EndUtc ([DateTime]::UtcNow) }
    }
    Start = {
        Write-Host '== 1. create the environment (Start-AzureEnv.ps1)'
        $global:LASTEXITCODE = 0
        & "$PSScriptRoot/Start-AzureEnv.ps1" @startArgs
        if ($LASTEXITCODE -ne 0) { throw "Start-AzureEnv.ps1 failed or was cancelled (exit code $LASTEXITCODE)." }
        if ($DryRun) {
            Write-Host "[dry-run] wait $RoleWaitSeconds s for the data roles; read the secrets file (values never printed)"
            Write-Host "[dry-run] az containerapp update --name $($ctx.App) --resource-group $($ctx.Rg) --min-replicas $Replicas --max-replicas $Replicas"
            return
        }
        $r = Read-LoadSecrets -Path $secretsPath
        $ctx.BaseUrl = $r.BaseUrl; $ctx.AppNs = $r.AppNs; $ctx.Conn = $r.Conn; $ctx.SqlName = $r.SqlName; $r = $null
        $ctx.Sub = (Invoke-AzProbe -Arguments @('account', 'show', '--query', 'id', '--output', 'tsv')).Output
        if ($RoleWaitSeconds -gt 0) { Write-Host "== 2. wait $RoleWaitSeconds s for the new data roles"; Start-Sleep -Seconds $RoleWaitSeconds }
        Write-Host "== 3. hold the replica count at $Replicas"
        Invoke-Az -Arguments @('containerapp', 'update', '--name', $ctx.App, '--resource-group', $ctx.Rg, '--min-replicas', "$Replicas", '--max-replicas', "$Replicas", '--output', 'none', '--only-show-errors')
        Wait-LoadAppReady $Replicas
        $w = Wait-LoadOldReplicasGone $Replicas
        Write-Host "  switch wait after holding the replicas: $w s"
        $ctx.Replicas = $Replicas
    }
    SetMode = { param($Mode, $Reps)
        if (-not $Reps) { $Reps = $Replicas }
        Write-Host "== mode: $Mode, replicas: $Reps"
        $a = @('containerapp', 'update', '--name', $ctx.App, '--resource-group', $ctx.Rg, '--output', 'none', '--only-show-errors')
        if ($Mode -ne $ctx.Mode) { if ($Mode -eq 'polling') { $a += @('--remove-env-vars', 'ServiceBus__Namespace') } else { $a += @('--set-env-vars', "ServiceBus__Namespace=$($ctx.AppNs)") } }
        if ($Reps -ne $ctx.Replicas) { $a += @('--min-replicas', "$Reps", '--max-replicas', "$Reps") }
        if ($DryRun) { Invoke-Az -DryRun -Arguments $a; Write-Host "[dry-run] wait for /health/ready and $Reps replica(s), then until the database shows alive = active = $Reps instances and /health/ready is 200 twice in a row (cap 10 min), then 20 s"; $ctx.Mode = $Mode; $ctx.Replicas = $Reps; return 0 }
        Invoke-Az -Arguments $a
        $ctx.Mode = $Mode; $ctx.Replicas = $Reps
        Wait-LoadAppReady $Reps
        $w = Wait-LoadOldReplicasGone $Reps   # the old revision drains for up to the termination grace period (330 s)
        Write-Host "  switch wait: $w s"
        return $w
    }
    RunCell = { param($Cell)
        Write-Host "== cell $($Cell.Name): $($Cell.Seconds) s"
        $res = [pscustomobject]@{ Cell = $Cell.Name; Mode = $Cell.Mode; Replicas = $Cell.Replicas; CancelSeen = $null; AliveStart = $null; AliveEnd = $null; HeartbeatStatements = $null; HeartbeatExpected = [math]::Round($Cell.Replicas * $Cell.Seconds / 5.0); Invalid = $false; InvalidReason = ''; Rate = $Cell.Rate; Seconds = $Cell.Seconds; StartUtc = $null; EndUtc = $null; Summary = $null; Aborted = $false; AbortReason = ''
            StatementsPerTask = $null; StatementsPerSecond = $null; StatementTypes = $null; DbCpuAvg = $null; DbCpuMax = $null; DtuMax = $null; AppCpuMaxCores = $null; MemoryMaxMiB = $null
            PerReplica = @(); SbIn = $null; SbOut = $null; SbThrottled = $null; SbServerErrors = $null; WarningCount = $null; CostUsd = (Get-LoadCellCost -PerHourUsd $cost.PerHourUsd -Seconds $Cell.Seconds) }
        if ($DryRun) { Write-Host "[dry-run] snapshot query statistics; $(if ($Cell.Idle) { "wait $($Cell.Seconds) s" } else { "python eng/azure/Measure-LoadClient.py --rate $($Cell.TasksPerSecond) --seconds $($Cell.Seconds) (watch error share and database saturation)" }); snapshot again"; return $res }
        $cellDir = Join-Path $rawDir ($Cell.Name -replace ':', '-'); New-Item -ItemType Directory -Path $cellDir -Force | Out-Null
        $before = $null; $after = $null
        try { $before = @(Invoke-LoadQuery $ctx.Conn $script:StatsQuery) } catch { Write-Host "  note: statistics snapshot failed: $($_.Exception.Message)" }
        $ic = Get-LoadInstanceCounts; if ($ic) { $res.AliveStart = $ic.Alive }
        $res.StartUtc = [DateTime]::UtcNow
        if ($Cell.Idle) { Start-Sleep -Seconds $Cell.Seconds }
        else {
            $py = Get-LoadPython
            $so = Join-Path $cellDir 'client.out.txt'; $se = Join-Path $cellDir 'client.err.txt'
            $p = Start-Process -FilePath $py -PassThru -NoNewWindow -RedirectStandardOutput $so -RedirectStandardError $se -ArgumentList @(
                (Join-Path $PSScriptRoot 'Measure-LoadClient.py'), '--base-url', $ctx.BaseUrl, '--rate', "$($Cell.TasksPerSecond)", '--seconds', "$($Cell.Seconds)", '--out', $cellDir)
            $deadline = [DateTime]::UtcNow.AddSeconds($Cell.Seconds + 300); $samples = @()
            try {
                while (-not $p.HasExited) {
                    Start-Sleep -Seconds 15
                    try { $r = (Invoke-LoadQuery $ctx.Conn $script:LatestQuery)[0]; $samples += [double]([math]::Max([math]::Max($r.avg_cpu_percent, $r.avg_data_io_percent), $r.avg_log_write_percent)) } catch { }
                    if (Test-DbSaturated -Samples $samples) { $res.Aborted = $true; $res.AbortReason = 'the database stayed at 95 % of its tier for 45 s'; break }
                    if ([DateTime]::UtcNow -gt $deadline) { $res.Aborted = $true; $res.AbortReason = 'the client did not finish in time'; break }
                }
            }
            finally { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }   # also on Ctrl+C
            if (-not $res.Aborted -and $p.ExitCode -eq 3) { $res.Aborted = $true; $res.AbortReason = 'more than 20 % of the tasks were in error' }
            $sj = Join-Path $cellDir 'summary.json'
            if (Test-Path -LiteralPath $sj) { $res.Summary = Get-Content -Raw -LiteralPath $sj | ConvertFrom-Json }
            elseif (-not $res.Aborted) { $res.Aborted = $true; $res.AbortReason = 'the client wrote no summary (see client.err.txt)' }
        }
        $res.EndUtc = [DateTime]::UtcNow
        $ic = Get-LoadInstanceCounts; if ($ic) { $res.AliveEnd = $ic.Alive }
        $v = Test-CellInstances -Expected $Cell.Replicas -AliveStart $res.AliveStart -AliveEnd $res.AliveEnd
        if ($v) { $res.Invalid = $true; $res.InvalidReason = $v; $res.Aborted = $true; if (-not $res.AbortReason) { $res.AbortReason = "INVALID measurement: $v" }; Write-Host "  INVALID: $v" }
        try { $after = @(Invoke-LoadQuery $ctx.Conn $script:StatsQuery) } catch { Write-Host "  note: statistics snapshot failed: $($_.Exception.Message)" }
        if ($before -and $after) {
            $d = Get-StatementDelta -Before $before -After $after
            $res.StatementTypes = $d.ByType
            $res.HeartbeatStatements = Get-HeartbeatStatementCount -Before $before -After $after
            $secs = ($res.EndUtc - $res.StartUtc).TotalSeconds
            $res.StatementsPerSecond = [math]::Round($d.Total / $secs, 2)
            if ($res.Summary -and $res.Summary.tasks) { $res.StatementsPerTask = [math]::Round($d.Total / $res.Summary.tasks, 2) }
            [IO.File]::WriteAllText((Join-Path $cellDir 'statements.json'), (@{ before = $before; after = $after } | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
        }
        if ($res.Summary -and $res.Summary.error_share -gt 0.2) { $res.Aborted = $true; if (-not $res.AbortReason) { $res.AbortReason = 'more than 20 % of the tasks were in error' } }
        return $res
    }
    Collect = { param($Results)
        if ($DryRun) { Write-Host "[dry-run] wait $CollectWaitSeconds s, then per cell: az monitor metrics list (database, app per replica, Service Bus), the database resource statistics and the application log query"; return }
        $loaded = @($Results | Where-Object { $_.EndUtc })
        if (-not $loaded) { return }
        Write-Host "== collect: wait $CollectWaitSeconds s for metrics and logs to arrive"; Start-Sleep -Seconds $CollectWaitSeconds
        $base = "/subscriptions/$($ctx.Sub)/resourceGroups/$($ctx.Rg)/providers"
        $dbId = "$base/Microsoft.Sql/servers/$($ctx.SqlName)/databases/app"
        $appId = "$base/Microsoft.App/containerApps/$($ctx.App)"
        $sbId = "$base/Microsoft.ServiceBus/namespaces/$($ctx.AppNs.Split('.')[0])"
        $ws = (Invoke-AzProbe -Arguments @('monitor', 'log-analytics', 'workspace', 'list', '--resource-group', $ctx.Rg, '--query', '[0].customerId', '--output', 'tsv', '--only-show-errors')).Output
        foreach ($r in $loaded) {
            $dir = Join-Path $rawDir ($r.Cell -replace ':', '-'); $from = $r.StartUtc.AddMinutes(-1); $to = $r.EndUtc.AddMinutes(1)
            Write-Host "  $($r.Cell)"
            $m = @{}
            foreach ($x in 'cpu_percent', 'dtu_consumption_percent', 'physical_data_read_percent', 'log_write_percent', 'workers_percent', 'connection_successful', 'connection_failed', 'deadlock') {
                $m[$x] = Get-LoadMetric -ResourceId $dbId -Metric $x -From $from -To $to -File (Join-Path $dir "sql-$x.json") }
            $cpuS = Get-MetricSummary $m['cpu_percent']; $dtuS = Get-MetricSummary $m['dtu_consumption_percent']
            $r.DbCpuAvg = $cpuS.Average; $r.DbCpuMax = $cpuS.Maximum; $r.DtuMax = $dtuS.Maximum
            try {   # the 15 s resource statistics, kept for about an hour
                $rows = Invoke-LoadQuery $ctx.Conn ("SELECT end_time, avg_cpu_percent, avg_data_io_percent, avg_log_write_percent, avg_memory_usage_percent, max_worker_percent FROM sys.dm_db_resource_stats WHERE end_time >= '{0}' AND end_time <= '{1}' ORDER BY end_time" -f $r.StartUtc.ToString('yyyy-MM-dd HH:mm:ss'), $r.EndUtc.ToString('yyyy-MM-dd HH:mm:ss'))
                if ($rows) {
                    $rows | Export-Csv -LiteralPath (Join-Path $dir 'sql-resource-stats.csv') -NoTypeInformation
                    $r.DbCpuAvg = [math]::Round(($rows | Measure-Object avg_cpu_percent -Average).Average, 2); $r.DbCpuMax = ($rows | Measure-Object avg_cpu_percent -Maximum).Maximum
                    $r.DtuMax = ($rows | ForEach-Object { [math]::Max([math]::Max($_.avg_cpu_percent, $_.avg_data_io_percent), $_.avg_log_write_percent) } | Measure-Object -Maximum).Maximum
                }
            } catch { Write-Host "    note: resource statistics: $($_.Exception.Message)" }
            foreach ($x in 'UsageNanoCores', 'WorkingSetBytes') {
                $j = Get-LoadMetric -ResourceId $appId -Metric $x -From $from -To $to -Filter "podName eq '*'" -Aggregations @('Maximum') -File (Join-Path $dir "app-$x.json")
                foreach ($p in @(ConvertTo-ReplicaMetric -Json $j -Metric $x)) {
                    $e = $r.PerReplica | Where-Object { $_.Name -eq $p.Name }
                    if (-not $e) { $e = [pscustomobject]@{ Name = $p.Name; CpuMaxCores = $null; MemoryMaxMiB = $null }; $r.PerReplica += $e }
                    if ($x -eq 'UsageNanoCores') { $e.CpuMaxCores = $p.Value } else { $e.MemoryMaxMiB = $p.Value }
                }
            }
            $r.AppCpuMaxCores = ($r.PerReplica | Measure-Object CpuMaxCores -Maximum).Maximum; $r.MemoryMaxMiB = ($r.PerReplica | Measure-Object MemoryMaxMiB -Maximum).Maximum
            [void](Get-LoadMetric -ResourceId $appId -Metric 'Requests' -From $from -To $to -Filter "statusCodeCategory eq '*'" -Aggregations @('Total') -File (Join-Path $dir 'app-Requests.json'))
            if ($r.Mode -eq 'broker') {
                $sb = @{}
                foreach ($x in 'IncomingMessages', 'OutgoingMessages', 'IncomingRequests', 'SuccessfulRequests', 'ThrottledRequests', 'ServerErrors', 'UserErrors', 'ServerSendLatency') {
                    $sb[$x] = Get-LoadMetric -ResourceId $sbId -Metric $x -From $from -To $to -File (Join-Path $dir "sb-$x.json") }
                [void](Get-LoadMetric -ResourceId $sbId -Metric 'ActiveMessages' -From $from -To $to -Filter "EntityName eq '*'" -Aggregations @('Average', 'Maximum') -File (Join-Path $dir 'sb-ActiveMessages.json'))
                $r.SbIn = (Get-MetricSummary $sb['IncomingMessages']).Total; $r.SbOut = (Get-MetricSummary $sb['OutgoingMessages']).Total
                $r.SbThrottled = (Get-MetricSummary $sb['ThrottledRequests']).Total; $r.SbServerErrors = (Get-MetricSummary $sb['ServerErrors']).Total
            }
            if ($ws) {   # the full text of every warning and error line of the cell, not capped
                $q = "ContainerAppConsoleLogs_CL | where TimeGenerated between (datetime($($from.ToString('o'))) .. datetime($($to.ToString('o')))) | where Log_s matches regex '(?i)warn|fail|error|exception' | project TimeGenerated, RevisionName_s, ContainerGroupName_s, Log_s | order by TimeGenerated asc"
                $lg = Invoke-AzProbe -Arguments @('monitor', 'log-analytics', 'query', '--workspace', $ws, '--analytics-query', $q, '--output', 'json', '--only-show-errors')
                if ($lg.Exit -eq 0 -and $lg.Output) { [IO.File]::WriteAllText((Join-Path $dir 'app-warnings.json'), $lg.Output, (New-Object Text.UTF8Encoding($false))); $r.WarningCount = @($lg.Output | ConvertFrom-Json).Count }
                $tasksCsv = Join-Path $dir 'tasks.csv'
                if (Test-Path -LiteralPath $tasksCsv) {   # server side cancel-seen: the sample logs tool_ended ... marker=<owner> ... outcome=cancelled
                    $q2 = "ContainerAppConsoleLogs_CL | where TimeGenerated between (datetime($($from.ToString('o'))) .. datetime($($to.ToString('o')))) | where Log_s has 'tool_ended' and Log_s has 'outcome=cancelled' | project TimeGenerated, Log_s | order by TimeGenerated asc"
                    $lc = Invoke-AzProbe -Arguments @('monitor', 'log-analytics', 'query', '--workspace', $ws, '--analytics-query', $q2, '--output', 'json', '--only-show-errors')
                    if ($lc.Exit -eq 0 -and $lc.Output) {
                        [IO.File]::WriteAllText((Join-Path $dir 'app-cancelled.json'), $lc.Output, (New-Object Text.UTF8Encoding($false)))
                        $r.CancelSeen = Get-CancelSeenStats -Tasks @(Import-Csv -LiteralPath $tasksCsv) -LogRows @($lc.Output | ConvertFrom-Json)
                    }
                }
            }
        }
    }
    Stop = {
        Write-Host "== teardown: Stop-AzureEnv.ps1 -Name $Name -Yes (always)"
        $global:LASTEXITCODE = 0
        & "$PSScriptRoot/Stop-AzureEnv.ps1" -Name $Name -Yes -DryRun:$DryRun | Out-Host
        return [int]$LASTEXITCODE
    }
}

$run = Invoke-LoadMeasureRun -Cells $cellList -Steps $steps -MaxMinutes $MaxMinutes -MaxUsd $MaxUsd -Prices $prices -Replicas $costReplicas -InitialReplicas $Replicas
$ctx.Conn = ''

if (-not $DryRun) {
    $commit = 'unknown'; try { $c = (& git -C $repoRoot rev-parse --short HEAD 2>$null); if ($c) { $commit = [string]$c } } catch { }
    $est = (Get-LoadMeasureCost -Prices $prices -Replicas $Replicas -Hours ([math]::Max(1, [math]::Ceiling((@($run.Results | ForEach-Object { $_.Seconds } | Measure-Object -Sum).Sum + 1500) / 3600.0)))).PeriodUsd
    $meta = [pscustomobject]@{ Name = $Name; Location = $Location; Started = $stamp; Commit = $commit; Replicas = $Replicas; Sku = 'S2'; Seconds = $Seconds; EstimateUsd = $est; PerHourUsd = $cost.PerHourUsd; TeardownExit = $run.TeardownExit; Reason = $run.Reason }
    New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $OutDir 'results.md'), (Format-LoadResults -Meta $meta -Results $run.Results -Skipped $run.Skipped), (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText((Join-Path $OutDir 'results.json'), (@{ meta = $meta; cells = $run.Results; skipped = $run.Skipped } | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
    Write-Host "Results: $(Join-Path $OutDir 'results.md')"
}
if ($run.TeardownExit -ne 0) {
    Write-Host "ERROR: the teardown of $Name did not finish clean. Finish it by hand: .\eng\azure\Stop-AzureEnv.ps1 -Name $Name"
    exit 1
}
if ($run.Failed -or $run.Skipped.Count -gt 0 -or @($run.Results | Where-Object { $_.Aborted }).Count -gt 0) {
    Write-Host "Load measurement INCOMPLETE ($($run.Reason)). The environment was dropped and nothing is left."
    exit 1
}
Write-Host "Load measurement $(if ($DryRun) { 'dry run done' } else { 'finished. The environment was dropped and nothing is left.' })"
exit 0
