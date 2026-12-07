<#
.SYNOPSIS
  Starts the sample deployment (several instances) and one MCP Inspector session per simulated client.
.PARAMETER Mode
  manual : opens one connected browser window per session and waits; you use the Inspector UI;
           the environment is removed when you press Enter (or Ctrl+C).
  auto   : runs the whole scenario in visible browser windows, writes a report, then removes everything.
.PARAMETER Instances
  Number of sample server instances (minimum 2: app1 and app2; more are app-extra replicas).
.PARAMETER Sessions
  Number of simulated client sessions (one Inspector and one owner "client-<n>" each).
.PARAMETER TasksPerSession
  auto mode only: tasks started by each session.
.PARAMETER NoFailure
  auto mode only: skip the failure scenarios (an instance is killed, another is stopped); saves about 5 minutes.
.PARAMETER WithBoard
  Also start the runtime board (live view of instances and tasks) at http://127.0.0.1:18090; all modes.
.PARAMETER WithAuth
  Also start a real OAuth login: Keycloak (Compose profile auth, port 18180), the authenticated sample (port 18200) and two extra
  Inspector sessions, alice and bob, that are NOT connected (you sign in). Modes manual and up; needs the .NET 10 SDK.
.PARAMETER AuthClient
  With -WithAuth: static (default) uses the registered client mcp-test-client; dynamic lets the Inspector register itself.
.PARAMETER KeepRunning
  auto mode only: leave the environment up afterwards (run Stop-InspectorEnv.ps1 yourself).
.PARAMETER Target
  local (default): the Compose sample on this machine. azure: the sample server of an on-demand Azure environment
  (profile hosting, created by eng\azure\Start-AzureEnv.ps1): no Docker; the Inspector sessions talk to its ingress URL as
  owner client-<n>. Modes manual, up and auto. Teardown never changes anything in Azure.
.PARAMETER AzureEnv
  With -Target azure (required): the environment name, e.g. dev1 (its secrets file .secrets\azure-env-<name>.json is read for the
  resource group and the URL, and by task-db.ps1 for the task database; passwords and connection strings are never printed).
.PARAMETER DryRun
  With -Target azure: print the plan and every az command (read-only and changing) and run nothing: no az call, no Inspector.
#>
[CmdletBinding()]
param(
    [ValidateSet('manual', 'auto', 'up')][string]$Mode = 'manual',
    [ValidateRange(2, 8)][int]$Instances = 3,
    [ValidateRange(1, 6)][int]$Sessions = 2,
    [ValidateRange(1, 6)][int]$TasksPerSession = 3,
    [switch]$NoFailure,
    [switch]$NoBrowserAutomation,
    [switch]$WithBoard,
    [switch]$WithAuth,
    [ValidateSet('static', 'dynamic')][string]$AuthClient = 'static',
    [switch]$KeepRunning,
    [ValidateSet('local', 'azure')][string]$Target = 'local',
    [string]$AzureEnv = '',
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$script:BoardOn = [bool]$WithBoard

$refusal = Test-StartParameters -Target $Target -AzureEnv $AzureEnv -WithBoard:$WithBoard -WithAuth:$WithAuth -DryRun:$DryRun -InstancesGiven:($PSBoundParameters.ContainsKey('Instances'))
if ($refusal) { Write-Host "ERROR: $refusal" -ForegroundColor Red; exit 1 }
$azEnv = $null
if ($Target -eq 'azure') {
    try { $azEnv = Read-AzureEnvFile $AzureEnv } catch { Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red; exit 1 }
    if ($DryRun) { Write-AzureDryRun -Env $azEnv -Mode $Mode -Sessions $Sessions -TasksPerSession $TasksPerSession -NoFailure:$NoFailure; exit 0 }
}
if ($WithAuth -and $Mode -eq 'auto') {
    Write-Host 'ERROR: -WithAuth is not supported in mode auto yet (the OAuth login is manual). Use -Mode manual or -Mode up.' -ForegroundColor Red
    exit 1
}
$exitCode = 0
$state = [ordered]@{ target = $Target; azure = $null; board = $(if ($WithBoard) { 'http://127.0.0.1:18090' } else { $null }); project = $script:Project; mode = $Mode; startedAt = (Get-Date).ToString('o'); instances = @(); sessions = @(); helperPids = @() }
try {
    # 1. Preconditions ------------------------------------------------------------------------
    Write-Step 'Checking prerequisites'
    $problems = @(Get-PrerequisiteProblems -Sessions $Sessions -NeedBrowser:($Mode -ne 'up') -WithBoard:$WithBoard -WithAuth:$WithAuth -Azure:($Target -eq 'azure'))
    if ($Target -eq 'azure') { $problems += @(Get-AzurePrerequisiteProblems $azEnv) }
    if ($problems) { throw ("Prerequisites are not met:`n  - " + ($problems -join "`n  - ")) }
    if (Read-State) { throw 'A previous environment is recorded (.state\state.json). Run Stop-InspectorEnv.ps1 first.' }

    Install-Dependencies
    Save-State $state   # from here on, teardown can clean up a partial start

    if ($Target -eq 'azure') {
        # 2. Azure: nothing is started; the replicas are read (read-only az command) -----------------------------------
        Write-Step "Azure environment $AzureEnv ($($azEnv.ResourceGroup)): reading the replicas (read-only)"
        $replicas = @(Get-AzureReplicas $azEnv)
        if ($replicas.Count -eq 0) { throw "The container app $($script:AzureAppName) has no running replica." }
        $list = @($replicas | ForEach-Object { @{ name = $_ } })
        $state.azure = [ordered]@{ env = $AzureEnv; resourceGroup = $azEnv.ResourceGroup; app = $script:AzureAppName; baseUrl = $azEnv.BaseUrl; secretsFile = $azEnv.SecretsFile }
        $state.instances = $list
        Save-State $state
    } else {
        # 2. Sample deployment ------------------------------------------------------------------
        Write-Step "Starting the sample deployment (PostgreSQL profile, $Instances instances); the first run builds the image"
        if ((Invoke-Compose @('up', '--build', '--wait')) -ne 0) { throw 'docker compose up failed' }
        $extra = $Instances - 2
        if ($extra -gt 0) {
            Write-Step "Adding $extra app-extra replica(s)"
            $code = Invoke-Compose @('up', '--wait', '--no-recreate', '--scale', "app-extra=$extra")
            if ($code -ne 0) { $code = Invoke-Compose @('up', '--wait', '--no-recreate', '--scale', "app-extra=$extra") }  # known: first call exits 1
            if ($code -ne 0) { throw 'scaling app-extra failed' }
        }
        $list = @(@{ name = 'app1'; port = 18081 }, @{ name = 'app2'; port = 18082 })
        for ($i = 1; $i -le $extra; $i++) {
            $mapping = (Get-ComposeOutput @('port', '--index', "$i", 'app-extra', '8080') | Select-Object -Last 1)
            if ($mapping -notmatch ':(\d+)\s*$') { throw "could not read the port of app-extra replica $i ($mapping)" }
            $list += @{ name = "app-extra-$i"; port = [int]$Matches[1] }
        }
        foreach ($inst in $list) {
            if (-not (Wait-Http "http://127.0.0.1:$($inst.port)/health/ready" 90)) { throw "instance $($inst.name) is not ready" }
        }
        $state.instances = $list
        Save-State $state
    }

    # 3. One Inspector per session ------------------------------------------------------------
    $node22 = Join-Path $script:Root 'node_modules\.bin\node.cmd'
    $launcher = Join-Path $script:Root 'node_modules\@modelcontextprotocol\inspector\clients\launcher\build\index.js'
    for ($s = 1; $s -le $Sessions; $s++) {
        $owner = "client-$s"
        $servers = [ordered]@{}
        if ($Target -eq 'azure') {
            # one entry: the ingress URL; the replicas are not addressable one by one
            $servers['azure'] = [ordered]@{ type = 'http'; url = "$($azEnv.BaseUrl)/mcp"; protocolEra = 'modern'; headers = [ordered]@{ 'X-Sample-Owner' = $owner } }
        } else {
            foreach ($inst in $list) {
                $servers[$inst.name] = [ordered]@{
                    type = 'http'; url = "http://127.0.0.1:$($inst.port)/mcp"; protocolEra = 'modern'
                    headers = [ordered]@{ 'X-Sample-Owner' = $owner }
                }
            }
        }
        $config = Join-Path $script:StateDir "session-$s.json"
        Write-Utf8NoBom $config ([ordered]@{ mcpServers = $servers } | ConvertTo-Json -Depth 6)
        $clientPort = 6300 + 10 * $s
        $token = New-Token
        $env:CLIENT_PORT = "$clientPort"; $env:MCP_SANDBOX_PORT = "$($clientPort + 1)"; $env:MCP_APP_ORIGIN_PORT = "$($clientPort + 2)"
        $env:MCP_AUTO_OPEN_ENABLED = 'false'; $env:MCP_INSPECTOR_API_TOKEN = $token
        $log = Join-Path $script:StateDir "inspector-$s.log"
        $p = Start-Process $node22 -ArgumentList "`"$launcher`"", '--web', '--config', "`"$config`"" -WindowStyle Hidden -PassThru `
            -RedirectStandardOutput $log -RedirectStandardError "$log.err"
        $assigned = $(if ($Target -eq 'azure') { 'azure' } else { $list[($s - 1) % $list.Count].name })
        $state.sessions += [ordered]@{ n = $s; owner = $owner; pid = $p.Id; clientPort = $clientPort; token = $token; assigned = $assigned
            url = "http://127.0.0.1:${clientPort}?MCP_INSPECTOR_API_TOKEN=$token" }
        Save-State $state
        Write-Step "Inspector session $s (owner $owner, instance $assigned) starting on port $clientPort"
    }
    Remove-Item Env:CLIENT_PORT, Env:MCP_SANDBOX_PORT, Env:MCP_APP_ORIGIN_PORT, Env:MCP_AUTO_OPEN_ENABLED, Env:MCP_INSPECTOR_API_TOKEN -ErrorAction SilentlyContinue
    foreach ($sess in $state.sessions) {
        if (-not (Wait-Http "http://127.0.0.1:$($sess.clientPort)" 60)) { throw "Inspector session $($sess.n) did not start (see .state\inspector-$($sess.n).log.err)" }
    }

    # 3b. OAuth mode: Keycloak, the authenticated sample, Inspectors for alice and bob ------------
    if ($WithAuth) { Start-AuthEnvironment -State $state -AuthClient $AuthClient }

    # 4. Hand over ------------------------------------------------------------------------
    Write-Host ''
    Write-Host 'Environment is up:' -ForegroundColor Green
    if ($Target -eq 'azure') {
        Write-Host "  target   azure environment $AzureEnv   server $($azEnv.BaseUrl)/mcp   (each window sends X-Sample-Owner: client-<n>)"
        $list | ForEach-Object { Write-Host ("  replica  {0}" -f $_.name) }
    } else {
        $list | ForEach-Object { Write-Host ("  instance {0,-12} http://127.0.0.1:{1}/mcp" -f $_.name, $_.port) }
    }
    $state.sessions | ForEach-Object { Write-Host ("  session {0} owner {1,-9} instance {2,-12} {3}" -f $_.n, $_.owner, $_.assigned, $_.url) }
    if ($WithBoard) { Write-Host '  runtime board   http://127.0.0.1:18090  (open it in a browser to watch instances and tasks live)' -ForegroundColor Cyan }
    if ($WithAuth) { Write-AuthBlock $state.auth }
    Write-Host ''

    if ($Mode -eq 'up') {
        Write-Host "Environment left running (mode 'up', for exploring or your own scripts). Remove it with Stop-InspectorEnv.ps1." -ForegroundColor Yellow
    } elseif ($Mode -eq 'manual') {
        if (-not $NoBrowserAutomation) {
            $h = Start-Process node -ArgumentList "`"$(Join-Path $script:Root 'open-sessions.mjs')`"", "`"$script:StateFile`"" -WindowStyle Hidden -PassThru `
                -RedirectStandardOutput (Join-Path $script:StateDir 'open-sessions.log') -RedirectStandardError (Join-Path $script:StateDir 'open-sessions.log.err')
            $state.helperPids += $h.Id; Save-State $state
            Write-Step 'Opening one browser window per session, already connected (first run: wait a few seconds)'
            if ($WithAuth) { Write-Host '  The alice and bob windows open too, not connected: switch on "authsample" and sign in.' }
        } else {
            Write-Host 'Open the URLs above in a browser and switch on the server in each Inspector.'
        }
        Write-Host 'Use the Inspector: Tools > work > fill "marker" > Execute Tool. Watch the Tasks panel.' -ForegroundColor Yellow
        Read-Host $(if ($Target -eq 'azure') { 'Press Enter here to close the Inspector windows (nothing in Azure is changed)' } else { 'Press Enter here to close everything and remove the environment' }) | Out-Null
    } else {
        $reports = Join-Path $script:Root 'reports'
        $out = Join-Path $reports (Get-Date -Format 'yyyyMMdd-HHmmss')
        New-Item -ItemType Directory -Force $out | Out-Null
        Write-Step "Running the automatic scenario ($Sessions sessions x $TasksPerSession tasks); report folder: $out"
        & node (Join-Path $script:Root 'run-scenario.mjs') $script:StateFile $out $TasksPerSession $(if ($NoFailure) { 'skip-failure' } else { 'with-failure' })
        $exitCode = $LASTEXITCODE
        Write-Step ("Scenario finished with exit code {0}; report: {1}" -f $exitCode, (Join-Path $out 'report.html'))
    }
}
catch {
    Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
    $exitCode = 1
}
finally {
    if ($exitCode -eq 0 -and ($Mode -eq 'up' -or ($Mode -eq 'auto' -and $KeepRunning))) {
        Write-Step 'Leaving the environment running; run Stop-InspectorEnv.ps1 to remove it.'
    } else {
        Stop-Environment -Target $Target | Out-Null
    }
}
exit $exitCode
