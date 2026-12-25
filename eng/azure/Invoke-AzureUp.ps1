# Creates the run's resource group, SQL server and (stage 2) hosting from deploy/azure/main.bicep (CLD-012).
#
#   powershell -File eng/azure/Invoke-AzureUp.ps1 -RunId <id> -Location <region> -Owner <who> [-DryRun]
#
# Stage 2, after the server exists and a database was created with New-RunDatabase.ps1:
#   ... -DeployHosting -SkipApp  -Image <ghcr image> -AllowedIpRanges <ip> -Database system   # environment + migrate job
#   (run Invoke-AzureMigrate.ps1)
#   ... -DeployHosting           -Image <ghcr image> -AllowedIpRanges <ip> -Database system   # adds the sample server
#
# The SQL administrator password comes from the environment variable MCPTASKS_SQL_ADMIN_PASSWORD, or is
# generated (32 characters) on the first deployment, or read back from this run's deployment record when
# -DeployHosting is given (the server keeps one password). It is masked in GitHub logs, handed to az
# through a temporary parameter file that is deleted afterwards, and kept only in the deployment record
# of this run (SETUP.md, Security). Requires `az login` (the workflow does it by OIDC).
# The hosting deployment also creates the run's Key Vault, its key and the managed identity of the app and
# the job (modules/key-vault.bicep); needs the right to write role assignments (the CI role has it with a
# condition, CLD-044; for a developer see SETUP.md section 20.2).
# In the hosting deployment the app and the migrate job use the admin login of the ephemeral test
# database; these scripts do not set up a separate application login.
# Opt-in, never used by the CI: -DeployServiceBus adds the Service Bus namespace (CLD-067; with -DeployHosting the
# sample server runs with the signal broker on its own namespace, CLD-069), and -DataPrincipalId gives the test
# identity its data roles (CLD-068).

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RunId,
    [Parameter(Mandatory)][string]$Location,
    [Parameter(Mandatory)][string]$Owner,
    [int]$ExpiresHours = 3,
    [string]$RunnerIp = '',
    [switch]$AllowAzureServices,
    [switch]$DeployHosting,
    [switch]$SkipApp,
    [string]$Image = '',
    # The developer environment without an external image (CLD-056): also create the run's Azure Container Registry
    # (name from Get-RegistryName) in this deployment, and with -DeployHosting the AcrPull role of the identity and
    # the registry settings of the app and the job. Pass it in every deployment of the run. The CI never does.
    [switch]$CreateRegistry,
    [string[]]$AllowedIpRanges = @(),
    [string]$Database = '',
    [switch]$EnableQueueScaling,
    [ValidateRange(60, 600)][int]$TerminationGracePeriodSeconds = 330,
    # The on-demand developer environment (Start-AzureEnv.ps1, CLD-045) passes mcptasks-dev, its extra tags and
    # up to 168 hours. The defaults are the CI behaviour and stay unchanged.
    [ValidateSet('mcptasks-ci', 'mcptasks-dev')][string]$Purpose = 'mcptasks-ci',
    [hashtable]$ExtraTags = @{},
    # Fixed value of the tag expires (yyyy-MM-ddTHH:mm:ssZ). Start-AzureEnv.ps1 computes it once and passes the same
    # value to every deployment of an environment, so that a repeated deployment writes identical tags. Empty (the CI
    # default) = the template computes it from the deployment time.
    [ValidatePattern('^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ)?$')][string]$ExpiresAt = '',
    # Opt-in (CLD-067 to CLD-069), never passed by the CI: the Service Bus namespace (name Get-ServiceBusName) of the
    # run. Pass the same switch in every deployment of a run.
    [switch]$DeployServiceBus,
    # The identity that runs the Service Bus tests gets their data roles (object id, not a secret).
    # (A dry run also accepts a placeholder such as <your object id>.)
    [string]$DataPrincipalId = '',
    [ValidateSet('User', 'ServicePrincipal', 'Group')][string]$DataPrincipalType = 'User',
    # Opt-in (CLD-077), never passed by the CI: Application Insights on the hosting workspace, an action group and the
    # alert rules (needs -DeployHosting; pass the same switch in every deployment of a run). -AlertEmails are the
    # receivers of the action group: your own values, none by default.
    [switch]$DeployMonitoring,
    [string[]]$AlertEmails = @(),
    # Opt-in (CLD-084), never passed by the CI: the scale-to-zero profile (needs -DeployHosting; pass the same switch in
    # every deployment of a run): the app scales to 0 replicas (maxReplicas 1), the busy-marker Storage account
    # (name Get-StorageAccountName) with its queue and roles. Refused with -EnableQueueScaling (CLD-085).
    [switch]$ScaleToZero,
    [switch]$DryRun
)

$ErrorActionPreference = 'Continue'
. "$PSScriptRoot/AzureCommon.ps1"

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$names = Get-RunNames $RunId
$maxHours = if ($Purpose -eq 'mcptasks-dev') { 168 } else { 6 }
if ($ExpiresHours -lt 1 -or $ExpiresHours -gt $maxHours) { throw "ExpiresHours must be 1 to $maxHours." }
if ($DeployHosting) {
    if (-not $Image) { throw 'DeployHosting needs -Image.' }
    if ($AllowedIpRanges.Count -lt 1) { throw 'DeployHosting needs -AllowedIpRanges: the sample server has no authentication.' }
    if ($Database -cnotmatch '^[a-z0-9][a-z0-9-]{0,39}$') { throw 'DeployHosting needs -Database (an existing database of this run).' }
}
if ($ScaleToZero -and -not $DeployHosting) { throw '-ScaleToZero needs -DeployHosting (it scales the sample server to zero). Nothing was created.' }
if ($ScaleToZero -and $EnableQueueScaling) {
    throw '-EnableQueueScaling is refused with -ScaleToZero: the mssql queue rule queries the database about every 30 seconds and would stop the serverless database from pausing. Nothing was created.'
}
if ($DataPrincipalId -and -not $DryRun -and $DataPrincipalId -notmatch '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$') {
    throw "-DataPrincipalId '$DataPrincipalId' is not an object id (GUID)."
}

$template = Join-Path $repoRoot 'deploy/azure/main.bicep'
if ($DryRun) {
    Write-Host "[dry-run] resource group $($names.ResourceGroup), deployment $($names.Deployment)"
    if ($CreateRegistry) {
        Write-Host "[dry-run] container registry $($names.Registry) (Basic, admin user disabled, no anonymous pull)$(if ($DeployHosting) { '; role AcrPull for the managed identity; the app and the migrate job pull with that identity' })"
    }
    if ($DeployServiceBus) {
        Write-Host "[dry-run] Service Bus namespace $($names.ServiceBus) (Standard, local auth off), queues work and signals; roles Azure Service Bus Data Sender and Data Receiver for $(if ($DataPrincipalId) { "the test identity $DataPrincipalId ($DataPrincipalType)" } else { 'no test identity' })"
        if ($DeployHosting) { Write-Host "[dry-run] Service Bus namespace $($names.AppServiceBus) of the sample server (its own, never used by the tests), the same queues; the same roles for the managed identity" }
    }
    if ($DeployMonitoring -and $DeployHosting) {
        Write-Host "[dry-run] monitoring (CLD-077): workspace-based Application Insights, its connection string as a secret of the app (APPLICATIONINSIGHTS_CONNECTION_STRING), an action group with $(@($AlertEmails).Count) e-mail receiver(s), alert rules (see SETUP.md section 25)"
    }
    if ($ScaleToZero) {
        Write-Host "[dry-run] scale to zero (CLD-084): Storage account $($names.StorageAccount) (no shared key) with the queue busy; roles Storage Queue Data Message Sender and Reader for the managed identity; the app scales to 0 replicas (maxReplicas 1) on an HTTP rule and a queue rule on the busy marker, never the mssql rule"
    }
    if ($DeployHosting) { Write-Host "[dry-run] sample server provider sqlserver$(if ($DeployServiceBus) { ", with the signal broker on $($names.AppServiceBus)" })" }
    Write-Host "[dry-run] parameter expiresAt = '$ExpiresAt'$(if (-not $ExpiresAt) { ' (empty: the template computes expires from the deployment time)' })"
    Invoke-Az -DryRun -Arguments @('deployment', 'sub', 'create', '--name', $names.Deployment,
        '--location', $Location, '--template-file', $template, '--parameters', '@<temporary parameter file>')
    return
}

$password = $env:MCPTASKS_SQL_ADMIN_PASSWORD
$appConn = ''
$migrateConn = ''
if ($DeployHosting) {
    $o = Get-RunDeploymentOutputs $RunId
    if (-not $password) { $password = $o.sqlAdminPassword.value }
    Write-Mask $password
    $conn = "Server=tcp:$($o.sqlServerFqdn.value),1433;Initial Catalog=$Database;User ID=$($o.sqlAdminLogin.value);Password=$password;Encrypt=True;TrustServerCertificate=False;Connection Timeout=60;"
    Write-Mask $conn
    $appConn = $conn
    $migrateConn = $conn
}
if (-not $password) { $password = New-SqlAdminPassword }
Write-Mask $password

$parameters = [ordered]@{
    runId                   = @{ value = $RunId }
    location                = @{ value = $Location }
    owner                   = @{ value = $Owner }
    purpose                 = @{ value = $Purpose }
    extraTags               = @{ value = $ExtraTags }
    expiresHours           = @{ value = $ExpiresHours }
    expiresAt              = @{ value = $ExpiresAt }
    sqlAdminPassword        = @{ value = $password }
    runnerIp                = @{ value = $RunnerIp }
    allowAzureServices      = @{ value = [bool]$AllowAzureServices }
    deployHosting           = @{ value = [bool]$DeployHosting }
    deployApp               = @{ value = (-not $SkipApp) }
    image                   = @{ value = $Image }
    deployRegistry          = @{ value = [bool]$CreateRegistry }
    registryName            = @{ value = $(if ($CreateRegistry) { $names.Registry } else { '' }) }
    allowedIpRanges         = @{ value = @($AllowedIpRanges) }
    appConnectionString     = @{ value = $appConn }
    migrateConnectionString = @{ value = $migrateConn }
    enableQueueScaling      = @{ value = [bool]$EnableQueueScaling }
    # The scaler uses the same login as the app: acceptable only for an ephemeral trial database. These
    # scripts do not create a read-only scaler login.
    scalerConnectionString  = @{ value = $(if ($EnableQueueScaling) { $appConn } else { '' }) }
    terminationGracePeriodSeconds = @{ value = $TerminationGracePeriodSeconds }
    # Stage 2 creates a Key Vault named from the run ID (so teardown can find it soft-deleted, CLD-043).
    keyVaultName            = @{ value = $names.KeyVault }
    deployServiceBus        = @{ value = [bool]$DeployServiceBus }
    serviceBusName          = @{ value = $(if ($DeployServiceBus) { $names.ServiceBus } else { '' }) }
    appServiceBusName       = @{ value = $(if ($DeployServiceBus -and $DeployHosting) { $names.AppServiceBus } else { '' }) }
    dataPrincipalId         = @{ value = $DataPrincipalId }
    dataPrincipalType       = @{ value = $DataPrincipalType }
    deployMonitoring        = @{ value = [bool]$DeployMonitoring }
    alertEmails             = @{ value = @($AlertEmails | Where-Object { $_ }) }
    scaleToZero             = @{ value = [bool]$ScaleToZero }
    busyStorageName         = @{ value = $(if ($ScaleToZero) { $names.StorageAccount } else { '' }) }
    maxReplicas             = @{ value = $(if ($ScaleToZero) { 1 } else { 4 }) }
}
$doc = [ordered]@{
    '$schema'      = 'https://schema.management.azure.com/schemas/2018-05-01/subscriptionDeploymentParameters.json#'
    contentVersion = '1.0.0.0'
    parameters     = $parameters
}

$file = Join-Path ([IO.Path]::GetTempPath()) ("mcptasks-up-" + [guid]::NewGuid().ToString('N') + '.json')
try {
    ($doc | ConvertTo-Json -Depth 8) | Set-Content -Path $file -Encoding ascii
    # A hosting deployment repeats the run's deployment name with other parameters. Without -ExpiresAt the template
    # uses the time of each deployment, so the expires tag moves forward (tags are updatable; the Key Vault key has none).
    Invoke-Az -Arguments @('deployment', 'sub', 'create', '--name', $names.Deployment,
        '--location', $Location, '--template-file', $template, '--parameters', "@$file",
        '--output', 'none')
}
finally {
    if (Test-Path $file) { Remove-Item -Force $file }
}
Write-Host "Deployed $($names.ResourceGroup). SQL server: $($names.SqlServer)"
