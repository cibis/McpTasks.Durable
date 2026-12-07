# Helpers of the Azure target (-Target azure). Dot-sourced by lib.ps1. Windows PowerShell 5.1 compatible.
# SAFETY: this file only READS Azure. Invoke-Az refuses every az command that is not on the read-only list below; the changes
# of the failure scenarios (revision restart) are made by the Node code of the automatic run, never by these scripts,
# and never by teardown. From the secrets file these functions keep the resource group and the base URL only; the connection string
# of the task database is read by task-db.ps1 alone (fixed read-only SELECTs), which never prints it or passes it on.

$script:AzureAppName = 'ca-sample'          # the container app of the on-demand environment (SETUP.md section 20)

# The az commands this file may run (the first words of the command line). Everything else is refused.
$script:AzureReadOnly = @(
    'version', 'account show', 'extension list',
    'containerapp show', 'containerapp replica list', 'containerapp ingress show')

function Test-AzureReadOnly([string[]]$Arguments) {
    $head = ($Arguments | Where-Object { $_ -notlike '-*' } | Select-Object -First 4) -join ' '
    foreach ($ok in $script:AzureReadOnly) { if ($head -eq $ok -or $head.StartsWith("$ok ")) { return $true } }
    return $false
}

function Invoke-Az([string[]]$Arguments) {
    <# Runs az (a function named az, as in the tests, wins over the program). Returns @{ Code; Out; Err } where Out is the
       standard output text and Err the first line of standard error or, when that is empty, of the output. #>
    if (-not (Test-AzureReadOnly $Arguments)) { throw "Refused: 'az $($Arguments -join ' ')' is not a read-only command; these scripts never change Azure." }
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $err = @()
        $out = & az @Arguments 2>&1 | ForEach-Object { if ($_ -is [System.Management.Automation.ErrorRecord]) { $err += "$_" } else { "$_" } }
        $code = $LASTEXITCODE
        return @{ Code = $code; Out = (@($out) -join "`n"); Err = $(if ($err.Count) { ($err -join ' ') } else { '' }) }
    } finally { $ErrorActionPreference = $previous }
}

function Test-AzureEnvName([string]$Name) { return [bool]($Name -cmatch '^[a-z0-9]([a-z0-9-]{0,14}[a-z0-9])?$') }

function Read-AzureEnvFile([string]$Name, [string]$Directory = (Join-Path $script:RepoRoot '.secrets')) {
    <# Returns @{ Name; ResourceGroup; BaseUrl; Profile; SecretsFile }; throws a readable message. Never returns or prints the passwords. #>
    if (-not (Test-AzureEnvName $Name)) { throw "-AzureEnv '$Name' is not a valid environment name (1 to 16 characters of a-z, 0-9 and -)." }
    $file = Join-Path $Directory "azure-env-$Name.json"
    if (-not (Test-Path $file)) { throw "No secrets file for the Azure environment '$Name' ($file). Create the environment first: .\eng\azure\Start-AzureEnv.ps1 -Name $Name -Profile hosting" }
    $json = Get-Content $file -Raw | ConvertFrom-Json
    $e = [ordered]@{ Name = $Name; ResourceGroup = [string]$json.resourceGroup; BaseUrl = ([string]$json.baseUrl).TrimEnd('/'); Profile = [string]$json.profile; SecretsFile = (Resolve-Path -LiteralPath $file).Path }
    if (-not $e.ResourceGroup) { throw "The secrets file of '$Name' has no resourceGroup." }
    if (-not $e.BaseUrl) { throw "The environment '$Name' has no sample server (baseUrl is missing: its profile is '$($e.Profile)'). The Inspector tests need the profile hosting." }
    return $e
}

function ConvertFrom-AzureReplicaOutput([string]$Text) {
    return @($Text -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -notmatch '^WARNING' })
}

function Get-AzureReplicas($Env) {
    $r = Invoke-Az @('containerapp', 'replica', 'list', '-g', $Env.ResourceGroup, '-n', $script:AzureAppName, '--query', '[].name', '-o', 'tsv')
    if ($r.Code -ne 0) { throw "az containerapp replica list failed: $(if ($r.Err) { $r.Err } else { $r.Out })" }
    return , @(ConvertFrom-AzureReplicaOutput $r.Out)
}

function Invoke-AzureTaskDb($Env, [string]$Action) {
    <# One fixed read-only query of task-db.ps1 in its own process. Returns the parsed answer: @{ ok; number; error; ... }. #>
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'task-db.ps1') -Action $Action -SecretsFile $Env.SecretsFile 2>$null
    } finally { $ErrorActionPreference = $previous }
    $line = @($out | Where-Object { "$_".StartsWith('{') }) | Select-Object -First 1
    if (-not $line) { return [pscustomobject]@{ ok = $false; number = 0; error = 'task-db.ps1 gave no answer' } }
    return $line | ConvertFrom-Json
}

function Get-AzureDatabaseProblem($Env) {
    <# $null when the task database answers, else a readable message. #>
    $a = Invoke-AzureTaskDb $Env 'instances'
    if ($a.ok) { return $null }
    $hint = ' The automatic run judges what ran from this database. Its SQL server only lets the public IPv4 addresses of its firewall rules through (Start adds yours): check yours with Invoke-RestMethod https://api.ipify.org and add it with az sql server firewall-rule create (deploy\azure\SETUP.md), or create the environment again.'
    return "The task database of the environment '$($Env.Name)' cannot be read$(if ($a.number) { " (SQL error $($a.number))" }): $($a.error)$hint"
}

function Get-AzureHealthStatus([string]$BaseUrl) {
    <# The HTTP status of GET <base>/health/ready through the ingress, 0 when there is no answer. #>
    try { return [int](Invoke-WebRequest -Uri "$BaseUrl/health/ready" -UseBasicParsing -TimeoutSec 15).StatusCode }
    catch {
        if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode }
        return 0
    }
}

function Get-AzurePrerequisiteProblems($Env) {
    <# Readable problems of the Azure target (empty when ready). Only reads. #>
    $problems = @()
    if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
        return @('The Azure CLI is not installed (az not found on the PATH). Install it: https://learn.microsoft.com/cli/azure/install-azure-cli')
    }
    $acct = Invoke-Az @('account', 'show', '--query', 'name', '-o', 'tsv')
    if ($acct.Code -ne 0) { return @('The Azure CLI is not logged in. Run: az login') }
    $ext = Invoke-Az @('extension', 'list', '--query', '[].name', '-o', 'tsv')
    $names = @(ConvertFrom-AzureReplicaOutput $ext.Out)
    if ($names -notcontains 'containerapp') { $problems += 'The Azure CLI extension "containerapp" is missing. Run: az extension add --name containerapp' }
    $app = Invoke-Az @('containerapp', 'show', '-g', $Env.ResourceGroup, '-n', $script:AzureAppName, '--query', 'name', '-o', 'tsv')
    if ($app.Code -ne 0) {
        $problems += "The container app '$($script:AzureAppName)' of the environment '$($Env.Name)' was not found in resource group $($Env.ResourceGroup) (the environment may be dropped, or another subscription is selected: az account show): $(if ($app.Err) { $app.Err } else { $app.Out })"
        return $problems
    }
    $status = Get-AzureHealthStatus $Env.BaseUrl
    if ($status -ne 200) {
        $hint = if ($status -eq 403 -or $status -eq 0) { ' The ingress only lets the address given at Start through (-AllowedIpRange, your public IPv4 then). If your address changed (VPN, other network), the call is refused or times out: check yours with Invoke-RestMethod https://api.ipify.org and re-run Start-AzureEnv.ps1 for a new environment, or add the range to the ingress.' } else { '' }
        $problems += "GET $($Env.BaseUrl)/health/ready from this machine answered $(if ($status) { $status } else { 'nothing (timeout or no connection)' }), not 200.$hint"
    }
    $database = Get-AzureDatabaseProblem $Env
    if ($database) { $problems += $database }
    return $problems
}

function Write-AzureStopNotice($Env) {
    Write-Host "The Azure environment stays up and keeps costing money; nothing in Azure was stopped, scaled or deleted." -ForegroundColor Yellow
    $name = if ($Env -and $Env.env) { $Env.env } else { '<name>' }
    Write-Host "Drop it when you are done:  .\eng\azure\Stop-AzureEnv.ps1 -Name $name" -ForegroundColor Yellow
}

function Test-StartParameters([string]$Target, [string]$AzureEnv, [switch]$WithBoard, [switch]$WithAuth, [switch]$DryRun, [switch]$InstancesGiven) {
    <# The parameter combinations Start-InspectorEnv.ps1 refuses. Returns the message, or $null when the combination is fine. #>
    if ($Target -ne 'azure') {
        if ($AzureEnv) { return '-AzureEnv only goes with -Target azure.' }
        if ($DryRun) { return '-DryRun is only available with -Target azure.' }
        return $null
    }
    if (-not $AzureEnv) { return '-Target azure needs -AzureEnv <name> (the environment created by eng\azure\Start-AzureEnv.ps1, e.g. dev1).' }
    if ($WithBoard) { return '-WithBoard is not supported with -Target azure: the runtime board reads a local database.' }
    if ($WithAuth) { return '-WithAuth is not supported with -Target azure: the plain sample of the Azure environment has no login (the owner comes from the X-Sample-Owner header).' }
    if ($InstancesGiven) { return '-Instances does not apply with -Target azure: the instances are the replicas of the Azure app.' }
    return $null
}

function Write-AzureDryRun($Env, [string]$Mode, [int]$Sessions, [int]$TasksPerSession, [switch]$NoFailure) {
    <# Prints the plan and every az command of an Azure run. Runs nothing, calls neither az nor Node scenarios. #>
    $rg = $Env.ResourceGroup
    Write-Host "DRY RUN (nothing is run, no az call is made): -Target azure -AzureEnv $($Env.Name) -Mode $Mode" -ForegroundColor Cyan
    Write-Host "  secrets file : .secrets\azure-env-$($Env.Name).json (resource group and URL; task-db.ps1 reads appDatabase.connectionString, never printed)"
    Write-Host "  resource group $rg, app $($script:AzureAppName)"
    Write-Host '  task database: fixed read-only SELECTs (task-db.ps1) on mcptasks.finished_tasks, active_tasks and instances; no request columns'
    Write-Host "  server       : $($Env.BaseUrl)/mcp  (owner header X-Sample-Owner: client-<n>, $Sessions Inspector session(s), ports from 6310)"
    Write-Host '  prerequisites: az installed and logged in; extension containerapp; GET /health/ready through the ingress = 200 and the task database readable from this machine; Node; Chrome'
    Write-Host '  teardown     : stops the local Inspector processes and deletes .state; calls no az command; Azure stays up (drop it with .\eng\azure\Stop-AzureEnv.ps1 -Name <name>)'
    Write-Host ''
    Write-Host 'az commands, as the code runs them (arguments in quotes contain spaces or operators):'
    $node = Get-Command node -ErrorAction SilentlyContinue
    if ($node) { & node (Join-Path $script:Root 'azure.mjs') plan $rg $script:AzureAppName }
    else { Write-Host '  (Node is not installed: the list of az commands cannot be printed)' }
    Write-Host ''
    switch ($Mode) {
        'auto' {
            Write-Host "Plan: $Sessions client window(s) x ($TasksPerSession long tasks + the short scenarios), then the checks of what ran from the task database (replica names are collected during the run)."
            Write-Host '      Claims only a server log could show are listed as "not checked on Azure".'
            if ($NoFailure) { Write-Host '      failure scenarios skipped (-NoFailure).' }
            else { Write-Host '      failure scenario: "restart" (revision restart). Crash and scale-in by one replica cannot be provoked in Azure and are skipped with a reason.' }
        }
        default { Write-Host "Plan: $Sessions Inspector window(s) connected to the Azure URL; you test by hand (mode $Mode)." }
    }
}
