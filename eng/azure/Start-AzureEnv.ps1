# Creates an on-demand Azure environment for ONE developer with their OWN `az login` (CLD-045 to CLD-049).
#
#   .\eng\azure\Start-AzureEnv.ps1 -Name dev1                         # database profile: SQL server + 1 database
#   .\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Databases 3 -Sku S1
#   .\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile hosting       # builds the sample image IN Azure (az acr build)
#   .\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile hosting -Image ghcr.io/<owner>/<image>:<tag>   # external image
#   .\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile scale-to-zero   # the sample server at zero replicas, a serverless database
#   .\eng\azure\Start-AzureEnv.ps1 -Name dev1 -DryRun                 # prints every az command, creates nothing
#
#   .\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile hosting -WithBoard   # also the runtime board on http://127.0.0.1:18090
#   .\eng\azure\Start-AzureEnv.ps1 -Name dev1 -WithServiceBus              # also a Service Bus namespace (CLD-068)
#
# -WithServiceBus: a Standard Service Bus namespace for the tests (queues work and signals), local auth off; you get
# its data roles (your object id, from Microsoft Graph or -DataPrincipalId). With hosting, the sample server runs with
# the signal broker on a SECOND namespace of its own (the tests need exclusive use of the leader session). Not a
# secret: the namespace is saved in the secrets file and printed as a load line.
#
# -WithBoard (hosting only, CLD-060): after the app is up, creates the read-only SQL user mcptasks_board on the task
# database `app` (generated password, never printed, only in the secrets file under `board`), and starts the runtime
# board on THIS machine (127.0.0.1, no login of its own) reading that database. No Azure resource, so the cost estimate
# does not change; the SQL firewall rule for your address (created above) is all it needs. Stop-AzureEnv.ps1 stops it.
#
# Drop it again with .\eng\azure\Stop-AzureEnv.ps1 -Name dev1. List environments with Show-AzureEnv.ps1.
#
# Profiles. database: resource group, Azure SQL server and the databases db1..dbN (run the SQL Server test suites
# against Azure SQL; cheap). hosting: additionally the database `app`, the Container Apps environment, the sample
# server (2 replicas), the migrate job, and the Key Vault that wraps the key ring (the CI stage 2 deployment).
# hosting without -Image (and without MCPTASKS_SAMPLE_IMAGE) also creates a Basic Azure Container Registry in the
# group and builds the image there with `az acr build` (no GitHub, no local Docker, no registry credential: the
# managed identity pulls with AcrPull); with -Image no registry is created (CLD-056).
#
# scale-to-zero (CLD-084 to CLD-092, opt-in): the hosting profile with ONLY the database `app`, a serverless database (auto-pause
# after 15 minutes, minimum 0.5 vCore), the sample server at zero replicas when idle (a client call wakes it; a queue rule on
# the busy marker in a Storage account keeps it while tasks run; at most 1 replica) and no polling of the database for scaling.
# It refuses -WithBoard (the board reads the database and keeps it awake), -WithMonitoring and -WithServiceBus (fixed costs)
# and any -Databases other than the default. -Image is optional exactly as for hosting. Still an on-demand developer
# environment: tags, expiry and the sweeper are the same; not a production template.
#
# Before anything is created: prerequisite check, the plan with the ESTIMATED COST PER HOUR and for the expiry
# period, and a confirmation (`Create? (y/N)`) unless -Yes. The SQL administrator password is generated here,
# never printed, and saved with the connection strings to .secrets/azure-env-<name>.json (gitignored, restricted
# to your account). It reaches the CI scripts through the process environment and a temporary parameter file, never
# a command line. Nothing is created in the CI naming space: resource group rg-mcptasks-dev-<name>, tag
# purpose=mcptasks-dev. The expires tag is a reminder: it deletes nothing by itself (see SETUP.md for the sweeper).
# Entra-only authentication of the SQL server (no password) is described in SETUP.md and not implemented.

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Name,
    [ValidateSet('database', 'hosting', 'scale-to-zero')][string]$Profile = 'database',
    [ValidateRange(1, 6)][int]$Databases = 1,
    [string]$Location = $env:MCPTASKS_AZURE_LOCATION,
    [string]$Subscription = '',
    [ValidateRange(1, 168)][int]$ExpiresHours = 8,
    [ValidateSet('S0', 'S1', 'S2')][string]$Sku = 'S1',
    [string]$Image = $env:MCPTASKS_SAMPLE_IMAGE,
    [string]$AllowedIpRange = '',
    [switch]$WithBoard,
    [ValidateRange(1024, 65535)][int]$BoardPort = 18090,
    # Opt-in (CLD-068, CLD-069): the Service Bus namespace of the environment, with its data roles for you (and, with
    # hosting, the sample server's own namespace with the roles for the managed identity).
    [switch]$WithServiceBus,
    # Opt-in (CLD-077, hosting only): Application Insights, an action group and the alert rules for the sample server.
    # -AlertEmails are the receivers of the action group (your own addresses; none by default, nothing is mailed).
    [switch]$WithMonitoring,
    [string[]]$AlertEmails = @(),
    # Your object id, when Microsoft Graph cannot be read (az ad signed-in-user show --query id --output tsv). Not a secret.
    [string]$DataPrincipalId = '',
    [switch]$Yes,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/AzureEnvCommon.ps1"
$profileName = $Profile

# 1. Arguments that can be checked without Azure.
Assert-EnvName $Name
$Location = Resolve-EnvLocation $Location
$scaleToZero = ($profileName -eq 'scale-to-zero')
$isHosting = Test-EnvHosting $profileName
if ($scaleToZero) {
    if ($WithBoard) { throw "-WithBoard is refused with -Profile scale-to-zero: the board reads the task database and would keep the serverless database awake (and the profile exists to let it pause). Nothing was created." }
    if ($WithMonitoring) { throw "-WithMonitoring is refused with -Profile scale-to-zero: alert rules and Application Insights have fixed monthly costs that defeat a profile whose point is to cost almost nothing while idle. Nothing was created." }
    if ($WithServiceBus) { throw "-WithServiceBus is refused with -Profile scale-to-zero: a Service Bus namespace is billed per hour whatever the load and the profile exists to cost almost nothing while idle. Nothing was created." }
}
[void](Get-EnvDatabaseNames -ProfileName $profileName -Databases $Databases)   # throws on too many (and on -Databases with scale-to-zero)
if ($WithBoard -and $profileName -ne 'hosting') {
    throw "-WithBoard needs -Profile hosting (the board reads the task database 'app' that only the hosting profile creates). Nothing was created."
}
if ($WithMonitoring -and $profileName -ne 'hosting') {
    throw "-WithMonitoring needs -Profile hosting (it monitors the sample server). Nothing was created."
}
# The image: an external one (-Image, no registry) or, for hosting without it, built in Azure into the run's registry.
$buildImage = ($isHosting -and -not $Image)
if ($isHosting -and $Image) {
    if ($Image -cnotmatch '^[A-Za-z0-9._/:@-]+$') { throw "Invalid -Image '$Image'." }
}
if (-not $isHosting) { $Image = '' }
$prices = Get-EnvPrices
$plan = Get-EnvPlan -Name $Name -ProfileName $profileName -Databases $Databases -Sku $Sku -ExpiresHours $ExpiresHours -Prices $prices -Registry:$buildImage `
    -ServiceBus:$WithServiceBus
$secretsPath = Get-EnvSecretsPath -Name $Name
$names = $plan.Names
$runId = $plan.RunId
if ($buildImage) { $Image = Get-EnvImageReference -LoginServer "$($names.Registry).azurecr.io" -RunId $runId }   # the real login server is read after the first deployment

# 2. Prerequisites.
if ($DryRun) { Write-Host '[dry-run] nothing is created and no az command is run; the commands below are what a real run does.' }
Write-Host '== prerequisites'
$pre = Test-EnvPrerequisites -ProfileName $profileName -Subscription $Subscription -DryRun:$DryRun -Registry:$buildImage -ServiceBus:$WithServiceBus -Monitoring:$WithMonitoring
foreach ($w in $pre.Warnings) { Write-Host "WARNING: $w" }
if ($pre.Errors.Count -gt 0) {
    $pre.Errors | ForEach-Object { Write-Host "ERROR: $_" }
    throw "Prerequisites not met ($($pre.Errors.Count)). Nothing was created."
}
$account = $pre.Account
# The test identity of the Service Bus data roles: you (CLD-068).
$dataPrincipal = [pscustomobject]@{ Id = ''; Type = 'User' }
if ($WithServiceBus) { $dataPrincipal = Get-EnvDataPrincipal -Account $account -Override $DataPrincipalId -DryRun:$DryRun }
$svcArgs = @{ DeployServiceBus = [bool]$WithServiceBus; DataPrincipalId = $dataPrincipal.Id; DataPrincipalType = $dataPrincipal.Type
    DeployMonitoring = [bool]$WithMonitoring; AlertEmails = @($AlertEmails) }
if ($WithBoard) {
    $boardErrors = @(Test-BoardPrerequisites)
    foreach ($e in $boardErrors) { Write-Host "$(if ($DryRun) { 'WARNING' } else { 'ERROR' }): $e" }
    if ($boardErrors.Count -gt 0 -and -not $DryRun) { throw 'Prerequisites of the board not met. Nothing was created.' }
    if (-not (Test-LocalPortFree $BoardPort) -and -not $DryRun) { throw "Port $BoardPort on 127.0.0.1 is in use: choose another with -BoardPort. Nothing was created." }
}

# 3. Refuse to touch an existing environment (it is never replaced or extended silently).
$exists = Invoke-AzProbe -DryRun:$DryRun -Arguments @('group', 'exists', '--name', $names.ResourceGroup, '--subscription', $account.Id)
if (-not $DryRun -and $exists.Output -eq 'true') {
    throw "Environment '$Name' already exists ($($names.ResourceGroup)). Nothing was changed. Use another name, or drop it first: .\eng\azure\Stop-AzureEnv.ps1 -Name $Name"
}
# A leftover subscription-level deployment record of an earlier environment of this name (for example of a group
# deleted by hand) pins its region and makes a Start in another region fail with InvalidDeploymentLocation
# (CLD-057). The group is gone, so a record of a developer environment of this very name is deleted below, after the
# confirmation; any other deployment of that name stops here. Read only.
$recordAction = [pscustomobject]@{ Action = 'none'; Message = '' }
if ($DryRun) { Invoke-Az -DryRun -Arguments @('deployment', 'sub', 'show', '--name', $names.Deployment, '--query', '<name, location, runId, purpose>') }
else {
    $recordAction = Get-DeploymentRecordAction -Record (Get-DeploymentRecord $runId) -RunId $runId
    if ($recordAction.Action -eq 'refuse') { throw "$($recordAction.Message) Nothing was changed." }
}
if (Test-Path -LiteralPath $secretsPath) { Write-Host "NOTE: an older secrets file for '$Name' exists and will be replaced: $secretsPath" }

# 4. The plan, the subscription and the confirmation.
Write-Host '== plan'
Write-Host "Subscription: $($account.Name) ($($account.Id))"
Format-EnvPlan -Plan $plan -Location $Location | ForEach-Object { Write-Host $_ }
if ($WithMonitoring) {
    Write-Host "  monitoring     : Application Insights on the group's Log Analytics workspace, an action group with $(@($AlertEmails | Where-Object { $_ }).Count) e-mail receiver(s), alert rules; usage priced, not in the estimate above (SETUP.md section 25)"
}
Write-Host "  secrets file   : $secretsPath"
if ($WithBoard) {
    Write-Host "  runtime board  : a local process on http://127.0.0.1:$BoardPort reading database 'app' as the read-only user $($script:BoardUser) (no Azure resource; the cost estimate above does not change)"
}
if ($DryRun) { Write-Host '[dry-run] no confirmation asked.' }
elseif (-not (Confirm-EnvAction -Prompt 'Create? (y/N)' -Yes:$Yes)) { Write-Host 'Cancelled. Nothing was created.'; exit 1 }
Set-EnvSubscription -Subscription $Subscription -DryRun:$DryRun
if ($Subscription -and -not $DryRun) { Write-Host "az default subscription is now $($account.Name) (az account set)." }

# 5. Create. The password lives in the process environment while the CI scripts run, then the caller's values are restored.
$saved = Save-EnvVars @('MCPTASKS_SQL_ADMIN_PASSWORD', 'MCPTASKS_SQLSERVER_CONNECTION', 'MCPTASKS_SYSTEM_TARGET',
    'MCPTASKS_AZURE_RESOURCE_GROUP', 'MCPTASKS_AZURE_APP_NAME', 'MCPTASKS_AZURE_BASE_URL')
$tags = New-EnvTags $plan
# Computed once: every deployment of this environment passes the same expires tag (a repeated deployment must not change values).
$expiresAt = $plan.ExpiresUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture)
$owner = $account.User
$ip = '<your public IP>'
$baseUrl = ''
$how = ''
$boardUrl = ''
$boardFailed = $false
try {
    if (-not $DryRun) {
        $password = New-SqlAdminPassword
        [Environment]::SetEnvironmentVariable('MCPTASKS_SQL_ADMIN_PASSWORD', $password, 'Process')
        $ip = Get-RunnerIp   # your public IPv4, from api.ipify.org (the firewall rule of the server and the ingress)
    }
    $range = if ($AllowedIpRange) { $AllowedIpRange } else { $ip }

    if ($recordAction.Action -eq 'delete') {
        Write-Host $recordAction.Message
        if (-not (Remove-DeploymentRecord -RunId $runId)) { throw "The leftover deployment record $($names.Deployment) could not be deleted: az deployment sub delete --name $($names.Deployment)" }
    }
    if ($DryRun) { Write-Host '[dry-run] a leftover deployment record of this environment name (any region) is deleted here first (az deployment sub delete --name <record>); another deployment of that name stops the script' }

    Write-Host "== 1. resource group and SQL server$(if ($buildImage) { ' and container registry' })"
    & "$PSScriptRoot/Invoke-AzureUp.ps1" -RunId $runId -Location $Location -Owner $owner -ExpiresHours $ExpiresHours `
        -RunnerIp $ip -Purpose mcptasks-dev -ExtraTags $tags -ExpiresAt $expiresAt -CreateRegistry:$buildImage @svcArgs -DryRun:$DryRun
    if ($DryRun) { Write-Host "[dry-run] read the server name, admin login$(if ($buildImage) { ' and the registry login server' })$(if ($WithServiceBus) { ', the Service Bus namespace' }) from the deployment outputs (az deployment sub show), write the secrets file" }
    else {
        $o = Get-RunDeploymentOutputs $runId
        $doc = [ordered]@{
            environment = $Name; resourceGroup = $names.ResourceGroup; profile = $profileName; location = $Location
            server = [string]$o.sqlServerFqdn.value; adminLogin = [string]$o.sqlAdminLogin.value; adminPassword = $password
            databases = @($plan.TestDatabases | ForEach-Object { [ordered]@{ name = $_; connectionString = (New-EnvConnectionString $o.sqlServerFqdn.value $_ $o.sqlAdminLogin.value $password) } })
        }
        if ($buildImage) {
            $loginServer = [string]$o.registryLoginServer.value
            if (-not $loginServer) { throw 'The deployment returned no registry login server.' }
            $Image = Get-EnvImageReference -LoginServer $loginServer -RunId $runId
            $doc['registry'] = [ordered]@{ name = [string]$o.registryName.value; loginServer = $loginServer; image = $Image }   # not secrets
        }
        # Not a secret: the namespace (the tests reach it with your az login, CLD-070).
        if ($WithServiceBus) {
            # namespace: the tests'; appNamespace: the sample server's own (hosting), never handed to the tests.
            $doc['serviceBus'] = [ordered]@{ namespace = [string]$o.serviceBusNamespace.value }
            if ($isHosting) { $doc['serviceBus']['appNamespace'] = [string]$o.appServiceBusNamespace.value }
        }
        if ($isHosting) { $doc['appName'] = 'ca-sample' }
        if ($isHosting) { $doc['appDatabase'] =[ordered]@{ name = 'app'; connectionString = (New-EnvConnectionString $o.sqlServerFqdn.value 'app' $o.sqlAdminLogin.value $password) } }
        $how = Save-EnvSecrets -Path $secretsPath -Document $doc
        Write-Host "Secrets file written ($how)."
    }

    Write-Host "== 2. databases ($(@($plan.AllDatabases) -join ', '))"
    & "$PSScriptRoot/New-RunDatabase.ps1" -RunId $runId -Phase dev -Names @($plan.AllDatabases) -Sku $Sku -RunnerIp $ip -Serverless:$scaleToZero -DryRun:$DryRun

    if ($isHosting) {
        if ($buildImage) {
            Write-Host "== 3. image: build in Azure into the registry $($names.Registry) (az acr build)"
            Invoke-EnvImageBuild -Registry $names.Registry -Image $Image -DryRun:$DryRun
            if (-not $DryRun) {
                [void](Save-EnvSecrets -Path $secretsPath -Document $doc)
                Write-Host "Image built and pushed: $Image"
            }
        }
        else { Write-Host '== 3. image: external image (-Image), nothing is built and no registry exists' }
        Write-Host '== 4. hosting: environment, Key Vault, migrate job'
        $global:LASTEXITCODE = 0
        & "$PSScriptRoot/Invoke-AzureUp.ps1" -RunId $runId -Location $Location -Owner $owner -ExpiresHours $ExpiresHours `
            -RunnerIp $ip -Purpose mcptasks-dev -ExtraTags $tags -ExpiresAt $expiresAt -AllowAzureServices -DeployHosting -SkipApp `
            -Image $Image -CreateRegistry:$buildImage -AllowedIpRanges $range -ScaleToZero:$scaleToZero -Database app @svcArgs -DryRun:$DryRun
        Write-Host '== 5. migrate'
        & "$PSScriptRoot/Invoke-AzureMigrate.ps1" -RunId $runId -DryRun:$DryRun
        if (-not $DryRun -and $LASTEXITCODE -ne 0) { throw 'The migrate job failed.' }
        Write-Host '== 6. sample server'
        & "$PSScriptRoot/Invoke-AzureUp.ps1" -RunId $runId -Location $Location -Owner $owner -ExpiresHours $ExpiresHours `
            -RunnerIp $ip -Purpose mcptasks-dev -ExtraTags $tags -ExpiresAt $expiresAt -AllowAzureServices -DeployHosting `
            -Image $Image -CreateRegistry:$buildImage -AllowedIpRanges $range -ScaleToZero:$scaleToZero -Database app @svcArgs -DryRun:$DryRun
        if ($DryRun) { Write-Host '[dry-run] wait until <base url>/health/ready answers 200 (Wait-AzureApp.ps1)' }
        else {
            $global:LASTEXITCODE = 0
            # scale-to-zero: the first call wakes the app and a paused database (up to 120 s of database wait, then the start): more time.
            & "$PSScriptRoot/Wait-AzureApp.ps1" -RunId $runId -TimeoutSeconds $(if ($scaleToZero) { 600 } else { 300 })
            if ($LASTEXITCODE -ne 0) { throw 'The sample server did not become ready.' }
            $baseUrl = [string][Environment]::GetEnvironmentVariable('MCPTASKS_AZURE_BASE_URL', 'Process')
            $doc['baseUrl'] = $baseUrl
            # The sample server's own namespace exists only after the hosting deployment: the first one (step 1) returned ''.
            if ($WithServiceBus) { $doc['serviceBus']['appNamespace'] = [string](Get-RunDeploymentOutputs $runId).appServiceBusNamespace.value }
            [void](Save-EnvSecrets -Path $secretsPath -Document $doc)
        }
        if ($WithBoard) {
            Write-Host '== 7. runtime board (local, read-only)'
            if ($DryRun) { Write-EnvBoardDryRun -Name $Name -Port $BoardPort }
            else {
                # A board failure does not undo the environment: it is ready, the board can be started again (Show-AzureBoard.ps1).
                try {
                    $boardCs = Initialize-EnvBoardSecret -Path $secretsPath -Name $Name
                    Write-Host "Read-only user $($script:BoardUser) ready on database app; connection string saved in the secrets file under 'board'."
                    $boardUrl = Start-EnvBoard -Name $Name -ConnectionString $boardCs -Port $BoardPort
                    $boardCs = $null
                }
                catch { $boardFailed = $true; Write-Host "ERROR (board): $($_.Exception.Message)" }
            }
        }
    }
}
catch {
    Write-Host "ERROR: $($_.Exception.Message)"
    Write-Host "Start failed. What was created so far is still there and billing: drop it with .\eng\azure\Stop-AzureEnv.ps1 -Name $Name"
    exit 1
}
finally {
    Restore-EnvVars $saved
    $password = $null
}

# 6. What to do next. Only the path is printed: the lines below READ the file.
Write-Host ''
if ($DryRun) { Write-Host "[dry-run] done. A real run ends with the lines below (path of the secrets file, load commands, Stop command)." }
else { Write-Host "Environment '$Name' is ready (profile $profileName). Estimated cost $($plan.Cost.PerHourUsd.ToString('N4', [Globalization.CultureInfo]::InvariantCulture)) USD per hour. The expiry tag ($($plan.ExpiresUtc.ToString('yyyy-MM-dd HH:mm')) UTC) is only a reminder: drop the environment yourself." }
Write-Host "Secrets file (contains the SQL password and connection strings; gitignored$(if ($how) { "; $how" })):"
Write-Host "  $secretsPath"
if (-not $scaleToZero) {
    Write-Host 'Load a database into the SQL Server tests (external mode) in PowerShell; nothing secret is printed:'
    Get-EnvLoadCommands -Path $secretsPath -Count @($plan.TestDatabases).Count | ForEach-Object { Write-Host "  $_" }
    Write-Host '  .\eng\test-azure-fast.ps1          # SQL Server conformance against that database'
}
if ($WithServiceBus) {
    Write-Host 'Load the Service Bus namespace (not a secret; the tests sign in with your az login):'
    Get-EnvServiceLoadCommands -Path $secretsPath -ServiceBus:$WithServiceBus | ForEach-Object { Write-Host "  $_" }
    Write-Host '  .\eng\test-azure-fast.ps1 -Tier broker   # Service Bus broker tests'
    Write-Host '  (a fresh data role can need some minutes before the first request is allowed)'
}
if ($isHosting) {
    $shown = if ($baseUrl) { $baseUrl } else { '<https url of the sample server, printed by a real run>' }
    Write-Host "Sample server: $shown   (reachable only from: $range)"
    if ($buildImage) {
        Write-Host "Container registry: $($names.Registry)   image: $Image   (not secrets; also in the secrets file)"
    }
    else { Write-Host "Image: $Image   (external, no registry)" }
}
if ($WithBoard) {
    if ($boardUrl) { Write-Host "Runtime board: $boardUrl   (this machine only, no login; read-only user $($script:BoardUser); stopped by Stop-AzureEnv.ps1)" }
    elseif ($DryRun) { Write-Host "Runtime board: http://127.0.0.1:$BoardPort   (a real run prints it after the health check)" }
    else { Write-Host "Runtime board NOT started. The environment is ready; try again with: .\eng\azure\Show-AzureBoard.ps1 -Name $Name" }
}
if ($scaleToZero) {
    Write-Host 'Scale to zero: with no call and no running task the sample server stops (0 replicas) and the database pauses after 15 minutes; the next call wakes both (the first answer can take a few minutes). Idle estimate per month is in the plan above.'
}
Write-Host 'See your environments:   .\eng\azure\Show-AzureEnv.ps1'
Write-Host "Drop it when done:       .\eng\azure\Stop-AzureEnv.ps1 -Name $Name"
if ($boardFailed) { exit 1 }
exit 0
