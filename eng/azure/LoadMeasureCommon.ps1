# Helpers of the Azure load measurement (CLD-081 to CLD-083), dot-sourced by Invoke-AzureLoadMeasure.ps1 and the
# self-test. Functions only: nothing runs when dot-sourced, nothing here calls Azure (the runner gets its steps as
# script blocks, so the self-test can drive it with fakes). Requires AzureEnvCommon.ps1 to be dot-sourced first.

$script:LoadRates = @('idle', '2', '10', '50')
$script:LoadModes = @('polling', 'broker')

# Path of the first of python3, python (every match on the PATH) that really runs and reports Python 3; null when none
# does. Skips stubs such as the Windows Store app execution alias, which prints "Python was not found" and exits non-zero.
function Find-WorkingPython {
    foreach ($c in 'python3', 'python') {
        foreach ($cmd in @(Get-Command $c -CommandType Application -All -ErrorAction SilentlyContinue)) {
            try {
                $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
                try { $v = (& $cmd.Source --version 2>&1 | Out-String); $ok = ($LASTEXITCODE -eq 0) } finally { $ErrorActionPreference = $old }
                if ($ok -and $v -match '^\s*Python 3\.') { return $cmd.Source }
            } catch { }
        }
    }
    return $null
}

# Pure. Replica count from the output of `az containerapp replica list --query "[].name" --output tsv` (a string, or an
# array of lines; CRLF, blank lines and az warning lines such as "WARNING: The behavior of this command has been altered
# ..." are ignored: a replica name has no space or colon). With -Revision only replicas of that revision are counted (a
# replica is named <revision>-<hash>-<hash>), so replicas of the previous revision, which linger during a revision change,
# do not count. Also accepts a bare number (the old `length(@)` form).
function ConvertTo-ReplicaCount {
    param($Output, [string]$Revision = '')
    $lines = @(@($Output) | ForEach-Object { "$_" -split "`r?`n" } | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^[A-Za-z0-9][A-Za-z0-9._-]*$' })
    if ($lines.Count -eq 1 -and $lines[0] -match '^\d+$') { return [int]$lines[0] }
    if ($Revision) { $lines = @($lines | Where-Object { $_.StartsWith("$Revision-") }) }
    return $lines.Count
}

# Pure. "polling:idle,broker:50" (or 'all') -> one object per cell. Each cell runs once, in the order given; a repeated
# cell, an unknown mode or rate, or an empty list is refused. idle = no load for IdleSeconds; a number = tasks per second
# for Seconds.
function ConvertTo-LoadCells {
    param([string]$List, [int]$Seconds = 180, [int]$IdleSeconds = 180, [int]$DefaultReplicas = 4)
    if ([string]::IsNullOrWhiteSpace($List)) { throw 'The cell list is empty. Use for example polling:idle,broker:50 or all.' }
    $items = if ($List.Trim() -ceq 'all') { @(foreach ($m in $script:LoadModes) { foreach ($r in $script:LoadRates) { "${m}:$r" } }) }
             else { @($List.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ }) }
    $cells = @(); $seen = @{}
    foreach ($i in $items) {
        if (-not ($i -cmatch '^(polling|broker):(idle|2|10|50|100)(@(\d+))?$')) { throw "Invalid cell '$i': use <polling|broker>:<idle|2|10|50|100>[@<replicas 1..10>]." }
        $rep = if ($Matches[4]) { [int]$Matches[4] } else { $DefaultReplicas }
        if ($rep -lt 1 -or $rep -gt 10) { throw "Invalid cell '$i': the replica count after @ must be 1 to 10." }
        if ($seen.ContainsKey($i)) { throw "The cell '$i' is listed twice (each cell runs once per run)." }
        $seen[$i] = $true
        $mode, $rest = $i.Split(':'); $rate = $rest.Split('@')[0]
        $cells += [pscustomobject]@{ Name = $i; Mode = $mode; Rate = $rate; Idle = ($rate -eq 'idle'); TasksPerSecond = $(if ($rate -eq 'idle') { 0 } else { [int]$rate })
            Seconds = $(if ($rate -eq 'idle') { $IdleSeconds } else { $Seconds }); Replicas = $rep }
    }
    if ($cells.Count -eq 0) { throw 'The cell list is empty.' }
    return $cells
}

# Pure. Number of mode or replica-count changes the run makes (the first cell always sets the mode).
function Get-LoadSwitchCount {
    param([object[]]$Cells, [int]$InitialReplicas = 4)
    $n = 0; $mode = $null; $rep = $InitialReplicas
    foreach ($c in @($Cells)) { if ($c.Mode -ne $mode -or $c.Replicas -ne $rep) { $n++; $mode = $c.Mode; $rep = $c.Replicas } }
    return $n
}

# Pure. True when the instance table shows exactly the expected instances, all alive, and the app is ready.
function Test-InstancesSettled {
    param([int]$Alive, [int]$Active, [int]$Expected, [bool]$Ready)
    return ($Ready -and $Alive -eq $Expected -and $Active -eq $Expected)
}

# Pure. Why a cell is invalid (empty when valid): the alive instances at its start or end differ from the replica count.
function Test-CellInstances {
    param([int]$Expected, $AliveStart, $AliveEnd)
    $bad = @()
    if ($null -ne $AliveStart -and $AliveStart -ne $Expected) { $bad += "alive instances at the start: $AliveStart, expected $Expected" }
    if ($null -ne $AliveEnd -and $AliveEnd -ne $Expected) { $bad += "alive instances at the end: $AliveEnd, expected $Expected" }
    return ($bad -join '; ')
}

# Pure. Executions of the heartbeat statement (an UPDATE of the instances table) between two statistics snapshots.
function Get-HeartbeatStatementCount {
    param([object[]]$Before, [object[]]$After)
    $b = @{}; foreach ($r in @($Before)) { $b[[string]$r.key] = $r }
    $n = 0.0
    foreach ($r in @($After)) {
        if ("$($r.text)" -notmatch '(?i)^\W*update\s+\S*instances\b') { continue }
        $o = $b[[string]$r.key]; $d = [double]$r.executions - $(if ($o) { [double]$o.executions } else { 0 })
        if ($d -gt 0) { $n += $d }
    }
    return $n
}

# Pure. Seconds since the epoch of the application timestamp at the start of a log line (2026-12-21T15:58:49.017Z,
# application clock, milliseconds); $Fallback (TimeGenerated, which lags by about 0.7 s) when the line has none.
function Get-LogLineTime {
    param([string]$Line, [string]$Fallback)
    $ci = [Globalization.CultureInfo]::InvariantCulture
    $s = if ("$Line" -match '^\s*(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z)') { $Matches[1] } else { $Fallback }
    return [DateTimeOffset]::Parse($s, $ci, [Globalization.DateTimeStyles]::AssumeUniversal).ToUnixTimeMilliseconds() / 1000.0
}

# Pure. Server side cancel-seen latency. $Tasks: rows of tasks.csv (kind, owner, c_sent in unix seconds). $LogRows: rows with
# TimeGenerated and Log_s of the `tool_ended ... marker=<owner> ... outcome=cancelled` lines. Joined by owner (the first
# line of an owner counts); ms = the timestamp at the start of the line (application clock) minus c_sent. Client and Azure
# clocks are not synchronised: only the difference between two runs is meaningful.
function Get-CancelSeenStats {
    param([object[]]$Tasks, [object[]]$LogRows)
    $sent = @{}
    foreach ($t in @($Tasks)) { if ($t.kind -eq 'cancel' -and $t.owner -and $t.c_sent) { $sent[[string]$t.owner] = [double]::Parse($t.c_sent, [Globalization.CultureInfo]::InvariantCulture) } }
    $seen = @{}
    foreach ($l in @($LogRows)) {
        if ("$($l.Log_s)" -notmatch 'outcome=cancelled' -or "$($l.Log_s)" -notmatch 'marker=(\S+)') { continue }
        $o = $Matches[1]
        if (-not $sent.ContainsKey($o)) { continue }
        $ts = Get-LogLineTime -Line ([string]$l.Log_s) -Fallback ([string]$l.TimeGenerated)
        if (-not $seen.ContainsKey($o) -or $ts -lt $seen[$o]) { $seen[$o] = $ts }
    }
    $v = @($seen.GetEnumerator() | ForEach-Object { ($_.Value - $sent[$_.Key]) * 1000 } | Sort-Object)
    $pc = { param($p) if ($v.Count) { [math]::Round($v[[math]::Min($v.Count - 1, [int][math]::Floor($p / 100.0 * $v.Count))], 1) } else { $null } }
    return [pscustomobject]@{ Cancels = $sent.Count; Matched = $v.Count; Median = (& $pc 50); P90 = (& $pc 90); Max = $(if ($v.Count) { [math]::Round($v[-1], 1) } else { $null }) }
}

# Pure. List-price estimate of the environment (hosting, one task database plus the unused db1, S2, two Service Bus
# namespaces, registry) with the app on $Replicas replicas, for $Hours started hours plus the one-off items.
# PerHourUsd is one billed hour of everything that runs.
function Get-LoadMeasureCost {
    param([object]$Prices, [int]$Replicas = 4, [double]$Hours = 1, [string]$Sku = 'S2')
    $one = { param([double]$h, [switch]$OneOff)
        $u = New-EnvUsage -ProfileName hosting -Databases 1 -Sku $Sku -Hours $h -OneOff:$OneOff -Registry -ServiceBus
        foreach ($a in $u.containerApps) { if ($a.name -eq 'sample') { $a.replicas = $Replicas } }
        return (Get-RunCostEstimate -Usage $u -Prices $Prices)
    }
    $hour = & $one 1
    $period = & $one ([math]::Max(1.0, [math]::Ceiling($Hours))) -OneOff
    return [pscustomobject]@{ PerHourUsd = $hour.AzureUsd; PeriodUsd = $period.AzureUsd; Lines = $period.Lines }
}

# Pure. Share of the hourly rate of one cell (pro rata; the bill counts started hours, so this is an attribution).
function Get-LoadCellCost {
    param([double]$PerHourUsd, [int]$Seconds)
    return [math]::Round($PerHourUsd * $Seconds / 3600.0, 4)
}

# Pure. Is a cap reached? The time cap counts from the start of the run; the spend is the estimate of the started hours
# so far (one-off items included). Returns Stop and the reason (empty while within both caps).
function Test-LoadCaps {
    param([datetime]$StartedUtc, [datetime]$NowUtc, [double]$MaxMinutes, [double]$MaxUsd, [object]$Prices, [int]$Replicas = 4, [int]$NextSeconds = 0)
    $elapsedMin = ($NowUtc - $StartedUtc).TotalMinutes
    if ($elapsedMin + $NextSeconds / 60.0 -gt $MaxMinutes) { return [pscustomobject]@{ Stop = $true; Reason = ('time cap: {0:N0} min used, the next cell needs {1:N1} min more, cap {2:N0} min' -f $elapsedMin, ($NextSeconds / 60.0), $MaxMinutes) } }
    $c = Get-LoadMeasureCost -Prices $Prices -Replicas $Replicas -Hours (($elapsedMin + $NextSeconds / 60.0) / 60.0)
    if ($c.PeriodUsd -gt $MaxUsd) { return [pscustomobject]@{ Stop = $true; Reason = ('spend cap: estimate {0:N2} USD after the next cell, cap {1:N2} USD' -f $c.PeriodUsd, $MaxUsd) } }
    return [pscustomobject]@{ Stop = $false; Reason = '' }
}

# Pure. True when the last $Consecutive samples (percent of the tier, newest last) are all at or above $Limit.
function Test-DbSaturated {
    param([double[]]$Samples, [double]$Limit = 95, [int]$Consecutive = 3)
    $s = @($Samples)
    if ($s.Count -lt $Consecutive) { return $false }
    foreach ($v in $s[($s.Count - $Consecutive)..($s.Count - 1)]) { if ($v -lt $Limit) { return $false } }
    return $true
}

# Pure. The first word of a statement text: SELECT, INSERT, UPDATE, DELETE, EXEC, MERGE, or OTHER.
function Get-StatementType([string]$Text) {
    $m = [regex]::Match(($Text + '').TrimStart([char[]]"( `r`n`t"), '^(?i)(select|insert|update|delete|exec|merge|with)')
    if (-not $m.Success) { return 'OTHER' }
    $w = $m.Groups[1].Value.ToUpperInvariant()
    if ($w -eq 'WITH') { return 'SELECT' }
    return $w
}

# Pure. Executions per statement type between two snapshots of the query statistics (rows with key, executions,
# cpuUs, text). A statement missing from the first snapshot counts fully. Also the total CPU in microseconds.
function Get-StatementDelta {
    param([object[]]$Before, [object[]]$After)
    $b = @{}
    foreach ($r in @($Before)) { $b[[string]$r.key] = $r }
    $types = @{}; $cpu = 0.0; $total = 0.0
    foreach ($r in @($After)) {
        $o = $b[[string]$r.key]
        $dn = [double]$r.executions - $(if ($o) { [double]$o.executions } else { 0 })
        if ($dn -le 0) { continue }
        $cpu += [double]$r.cpuUs - $(if ($o) { [double]$o.cpuUs } else { 0 })
        $t = Get-StatementType $r.text
        if (-not $types.ContainsKey($t)) { $types[$t] = 0.0 }
        $types[$t] += $dn; $total += $dn
    }
    return [pscustomobject]@{ Total = $total; ByType = $types; CpuUs = $cpu }
}

# Pure. Per replica maximum of one Container Apps metric from an `az monitor metrics list --filter "podName eq '*'"`
# answer (the dimension is podName, "podname" in the answer, matched case-insensitively; the value is the pod name). UsageNanoCores -> cores (nanocores / 1e9),
# WorkingSetBytes -> MiB. Returns objects with Name and Value, one per replica.
function ConvertTo-ReplicaMetric {
    param([object]$Json, [string]$Metric)
    $out = @()
    foreach ($m in @($Json.value)) { foreach ($ts in @($m.timeseries)) {
        $rn = [string](@($ts.metadatavalues | Where-Object { $_.name.value -eq 'podName' })[0].value)
        $mx = ($ts.data | ForEach-Object { $_.maximum } | Where-Object { $null -ne $_ } | Measure-Object -Maximum).Maximum
        if ($null -eq $mx) { continue }
        $out += [pscustomobject]@{ Name = $rn; Value = $(if ($Metric -eq 'UsageNanoCores') { [math]::Round($mx / 1e9, 3) } else { [math]::Round($mx / 1MB, 1) }) }
    } }
    return $out
}

# Pure. min, average, max and sum of the points of one `az monitor metrics list` answer (all series, all aggregations
# that are present). $Json is the parsed answer or $null.
function Get-MetricSummary {
    param([object]$Json)
    $vals = @()
    foreach ($m in @($Json.value)) { foreach ($ts in @($m.timeseries)) { foreach ($d in @($ts.data)) { $vals += $d } } }
    $avg = @($vals | ForEach-Object { $_.average } | Where-Object { $null -ne $_ })
    $max = @($vals | ForEach-Object { $_.maximum } | Where-Object { $null -ne $_ })
    $tot = @($vals | ForEach-Object { $_.total } | Where-Object { $null -ne $_ })
    return [pscustomobject]@{
        Points = $vals.Count
        Average = $(if ($avg.Count) { [math]::Round(($avg | Measure-Object -Average).Average, 3) } else { $null })
        Maximum = $(if ($max.Count) { [math]::Round(($max | Measure-Object -Maximum).Maximum, 3) } else { $null })
        Total = $(if ($tot.Count) { [math]::Round(($tot | Measure-Object -Sum).Sum, 3) } else { $null })
    }
}

# ---- cost ledger ---------------------------------------------------------------------------------------------------

# Adds an open entry (endUtc null) to the ledger file (created when missing) and returns its name. Throws when the file
# cannot be written: the run must not start without it.
function Add-LoadLedgerEntry {
    param([string]$Path, [string]$Name, [double]$HourlyRateUsd, [datetime]$StartUtc)
    $doc = if (Test-Path -LiteralPath $Path) { Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json } else { [pscustomobject]@{ note = 'Estimate ledger of the throw-away environments (list prices).'; entries = @() } }
    $entries = @($doc.entries) + [pscustomobject]@{ name = $Name; startUtc = $StartUtc.ToString('o'); endUtc = $null; hourlyRateUsd = $HourlyRateUsd }
    $doc.entries = $entries
    $dir = Split-Path $Path -Parent
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    [IO.File]::WriteAllText($Path, (($doc | ConvertTo-Json -Depth 6) + "`n"), (New-Object Text.UTF8Encoding($false)))
}

function Close-LoadLedgerEntry {
    param([string]$Path, [string]$Name, [datetime]$EndUtc)
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $doc = Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json
    foreach ($e in @($doc.entries)) { if ($e.name -ceq $Name -and -not $e.endUtc) { $e.endUtc = $EndUtc.ToString('o') } }
    [IO.File]::WriteAllText($Path, (($doc | ConvertTo-Json -Depth 6) + "`n"), (New-Object Text.UTF8Encoding($false)))
}

# ---- the run ---------------------------------------------------------------------------------------------------------

# Runs the cells and ALWAYS the teardown. $Steps holds script blocks:
#   Start { }                 create the environment (throws on failure)
#   SetMode { param($Mode, $Replicas) }  switch the app to the mode and replica count, wait until it is ready and no replica of an
#                             older revision is left; returns the seconds waited for that
#   RunCell { param($Cell) }  run one cell, return its result object
#   Collect { param($Results) }  fetch metrics and logs of the cells (after the last one, before the teardown)
#   Stop { }                  drop the environment; returns the exit code (0 = nothing left)
#   Ledger { param($Phase) }  'open' (before Start; a failure refuses the run) or 'close' (in finally)
#   Now { }                   the clock (UTC)
# A cell that fails, a cap that is reached or Ctrl+C ends the cells; Collect still runs for what was done (not after
# Ctrl+C), then Stop runs in finally. $ReserveSeconds is what Collect and the teardown still need after a cell: a cell
# starts only when it, its switch and the reserve fit in both caps. Returns Failed, Results, Skipped, TeardownExit, Reason.
function Invoke-LoadMeasureRun {
    param([object[]]$Cells, [hashtable]$Steps, [double]$MaxMinutes, [double]$MaxUsd, [object]$Prices, [int]$Replicas = 4, [int]$ReserveSeconds = 900, [int]$InitialReplicas = 4)
    & $Steps.Ledger 'open'
    $started = $false; $failed = $false; $reason = ''; $teardown = 0
    $results = @(); $skipped = @(); $mode = $null; $curRep = $InitialReplicas
    $t0 = & $Steps.Now
    try {
        $started = $true     # from here on, whatever Start created is dropped in finally
        & $Steps.Start
        foreach ($c in $Cells) {
            if ($failed -or $reason) { $skipped += $c.Name; continue }
            $switch = ($c.Mode -ne $mode -or $c.Replicas -ne $curRep)
            # a switch (new revision, drain of the old one, settle) is allowed 6 minutes
            $cap = Test-LoadCaps -StartedUtc $t0 -NowUtc (& $Steps.Now) -MaxMinutes $MaxMinutes -MaxUsd $MaxUsd -Prices $Prices -Replicas $Replicas -NextSeconds ($c.Seconds + $(if ($switch) { 360 } else { 0 }) + $ReserveSeconds)
            if ($cap.Stop) { $reason = $cap.Reason; $skipped += $c.Name; continue }
            $waited = $null
            if ($switch) { $waited = @(& $Steps.SetMode $c.Mode $c.Replicas)[-1]; $mode = $c.Mode; $curRep = $c.Replicas }
            $r = @(& $Steps.RunCell $c)[-1]
            Add-Member -InputObject $r -NotePropertyName SwitchWaitSeconds -NotePropertyValue $waited -Force
            $results += $r
            if ($r.Aborted) { $reason = "cell $($c.Name) stopped: $($r.AbortReason)"; }
        }
        & $Steps.Collect $results
    }
    catch {
        $failed = $true; $reason = $_.Exception.Message
        Write-Host "ERROR: $reason"
    }
    finally {
        if ($started) { $teardown = [int]@(& $Steps.Stop)[-1] }
        & $Steps.Ledger 'close'
    }
    return [pscustomobject]@{ Failed = $failed; Results = $results; Skipped = $skipped; TeardownExit = $teardown; Reason = $reason }
}

# Pure. The Markdown of one run: setup, workload, per cell latency, database, application and broker, errors, cost.
# $Meta: Name, Location, Started, Commit, Replicas, Sku, Seconds, EstimateUsd, PerHourUsd, TeardownExit, Reason.
function Format-LoadResults {
    param([object]$Meta, [object[]]$Results, [string[]]$Skipped = @())
    $f = { param($v) if ($null -eq $v) { '-' } else { [string]$v } }
    $L = New-Object System.Collections.Generic.List[string]
    $L.Add('# Azure load measurement'); $L.Add('')
    $L.Add('## Setup'); $L.Add('')
    foreach ($p in @(@('Started (UTC)', $Meta.Started), @('Environment', $Meta.Name), @('Region', $Meta.Location), @('Commit', $Meta.Commit),
            @('Database tier', "$($Meta.Sku), one task database"), @('Replicas', "$($Meta.Replicas) (minimum and maximum), 0.5 vCPU and 1 GiB each"),
            @('Options changed from the defaults', 'replica count only; polling mode removes ServiceBus__Namespace from the app'),
            @('Estimated cost of the run', ('{0:N2} USD at list prices ({1:N4} USD per hour)' -f $Meta.EstimateUsd, $Meta.PerHourUsd)),
            @('Teardown', $(if ($Meta.TeardownExit -eq 0) { 'verified clean' } else { 'NOT clean: finish by hand' })),
            @('Stopped early', $(if ($Meta.Reason) { $Meta.Reason } else { 'no' })))) { $L.Add("- $($p[0]): $($p[1])") }
    $L.Add(''); $L.Add('## Workload'); $L.Add('')
    $L.Add("Tools sleep (2 to 5 s, cancelled ones 120 s) and ask; 10 % cancels, 10 % answers; one owner per task; the client polls tasks/get every 0.3 s from the machine that runs the script, through the public address of the app; $($Meta.Seconds) s per loaded cell, no warm-up; every cell once.")
    $L.Add(''); $L.Add('## Cells'); $L.Add('')
    $L.Add('| Cell | Replicas | Switch wait s | Alive at start / end | Heartbeat statements (expected) | Tasks | Errors | Submit p50 / p99 ms | Pick-up p50 / p99 ms | Cancel p50 / max ms | Answer p50 / max ms | Read p50 ms | Statements per task | DB CPU avg / max % | DTU max % | App CPU max (cores) | Memory max MiB | SB messages in / out | SB throttled / server errors | Est. cost USD | Statements per s | Cancel seen p50 / p90 / max ms (matched of cancels) |')
    $L.Add('|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|')
    foreach ($r in $Results) {
        $s = $r.Summary
        $cs = if ($null -ne $r.CancelSeen) { "$(& $f $r.CancelSeen.Median) / $(& $f $r.CancelSeen.P90) / $(& $f $r.CancelSeen.Max) ($($r.CancelSeen.Matched) of $($r.CancelSeen.Cancels))" } else { '-' }
        $al = "$(& $f $r.AliveStart) / $(& $f $r.AliveEnd)"; if ($r.Invalid) { $al += ' INVALID' }
        $hb = if ($null -ne $r.HeartbeatStatements) { "$([math]::Round($r.HeartbeatStatements)) ($($r.HeartbeatExpected))" } else { '-' }
        $L.Add(('| {0} | {24} | {25} | {27} | {28} | {1} | {2} | {3} / {4} | {5} / {6} | {7} / {8} | {9} / {10} | {11} | {12} | {13} / {14} | {15} | {16} | {17} | {18} / {19} | {20} / {21} | {22} | {23} | {26} |' -f $r.Cell,
                (& $f $s.tasks), (& $f $s.errors), (& $f $s.submit_ms.p50), (& $f $s.submit_ms.p99), (& $f $s.pickup_ms.p50), (& $f $s.pickup_ms.p99),
                (& $f $s.cancel_to_cancelled_ms.p50), (& $f $s.cancel_to_cancelled_ms.max), (& $f $s.answer_to_completed_ms.p50), (& $f $s.answer_to_completed_ms.max),
                (& $f $s.read_ms.p50), (& $f $r.StatementsPerTask), (& $f $r.DbCpuAvg), (& $f $r.DbCpuMax), (& $f $r.DtuMax),
                (& $f $r.AppCpuMaxCores), (& $f $r.MemoryMaxMiB), (& $f $r.SbIn), (& $f $r.SbOut), (& $f $r.SbThrottled), (& $f $r.SbServerErrors), (& $f $r.CostUsd), (& $f $r.StatementsPerSecond), (& $f $r.Replicas), (& $f $r.SwitchWaitSeconds), $cs, $al, $hb))
    }
    $L.Add(''); $L.Add('## Application per replica (maximum over the cell)'); $L.Add('')
    $L.Add('| Cell | Replica | CPU max (cores) | Memory max MiB |'); $L.Add('|---|---|---|---|')
    foreach ($r in $Results) { foreach ($p in @($r.PerReplica)) { $L.Add("| $($r.Cell) | $($p.Name) | $($p.CpuMaxCores) | $($p.MemoryMaxMiB) |") } }
    $L.Add(''); $L.Add('## Statements per type and warnings'); $L.Add('')
    foreach ($r in $Results) {
        $types = if ($r.StatementTypes) { (@($r.StatementTypes.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name) $([math]::Round($_.Value))" }) -join ', ') } else { '-' }
        $L.Add("- $($r.Cell): $types; application warnings and errors: $(& $f $r.WarningCount) (full text in the raw folder)")
    }
    foreach ($x in @($Skipped)) { $L.Add("| $x | not run (cap, earlier failure or stop) |") }
    $L.Add(''); $L.Add('## Observations and limits'); $L.Add('')
    $L.Add('- Latencies are seen by the client over the internet; pick-up is the time until the first poll sees the task running (resolution 0.3 s). Database and Service Bus figures come from the service metrics (one-minute points, a few minutes late) and the query statistics of the database (plan cache; a statement evicted during a cell is missed).')
    $L.Add('- The cost per cell is its share of the hourly list price (an attribution, not a bill); the environment is billed per started hour. The results apply to the tier used (up to S2).')
    $L.Add('- Switch wait: after every new revision (mode or replica change) the run waited until the instance table of the database showed exactly the expected instances alive and active and the app ready (cap 10 min, then 20 s settle); a measurement with old instances alive would be invalid, so the run stops if the cap is hit. The column shows the seconds waited before the cell.')
    $L.Add('- Alive at start / end: instances with a lease of more than 60 s left; a cell where either differs from the replica count is INVALID and stops the run. Heartbeat statements: executions of the UPDATE of the instances table in the cell against replicas x seconds / 5 (a statement-text heuristic).')
    foreach ($r in $Results) { if ($r.Invalid) { $L.Add("- Cell $($r.Cell) is INVALID: $($r.InvalidReason).") } }
    $L.Add('- Cancel seen: server side, the application timestamp at the start of the `tool_ended ... outcome=cancelled` line of the cell minus the client send time of the cancel. The client and Azure clocks are not synchronised, so only the DIFFERENCE between the two modes is meaningful, not the absolute value.')
    foreach ($r in $Results) { if ($r.Aborted) { $L.Add("- Cell $($r.Cell) was stopped: $($r.AbortReason).") } }
    return ($L -join "`n") + "`n"
}
