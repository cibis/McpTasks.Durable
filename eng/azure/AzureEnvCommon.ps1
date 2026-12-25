# Shared helpers of the on-demand developer environment (CLD-045 to CLD-052): Start-AzureEnv.ps1,
# Stop-AzureEnv.ps1, Show-AzureEnv.ps1. Dot-source it: . "$PSScriptRoot/AzureEnvCommon.ps1"
# Windows PowerShell 5.1 and PowerShell 7. Pure functions are covered by Test-AzureScripts.ps1.
# No secret is ever written to the console by these helpers; the only file that holds one is the per-environment
# file under the gitignored folder .secrets/ (Save-EnvSecrets).

. "$PSScriptRoot/AzureCommon.ps1"
. "$PSScriptRoot/Get-RunCostEstimate.ps1"   # functions only: its main block does not run when dot-sourced

$script:EnvPurpose = 'mcptasks-dev'
$script:EnvNamePattern = '^[a-z0-9]([a-z0-9-]{0,14}[a-z0-9])?$'
$script:EnvRepoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent

# ---- names ---------------------------------------------------------------------------------------------------

function Test-EnvName([string]$Name) { return ($Name -cmatch $script:EnvNamePattern) }

function Assert-EnvName([string]$Name) {
    if (-not (Test-EnvName $Name)) {
        throw "Invalid environment name '$Name': 1 to 16 characters of a-z, 0-9 and -, starting and ending with a letter or digit."
    }
}

# The run ID of an environment ('dev-<name>', at most 20 characters), so that every CI helper (names, vault name,
# Test-AzureClean, Invoke-AzureDown) works on it unchanged. Resource group: rg-mcptasks-dev-<name>.
function Get-EnvRunId([string]$Name) { Assert-EnvName $Name; return "dev-$Name" }

# True for the profiles that deploy the Container Apps hosting: hosting and the scale-to-zero profile (CLD-090).
function Test-EnvHosting([string]$ProfileName) { return ($ProfileName -in 'hosting', 'scale-to-zero') }

# Test databases db1..dbN; the hosting profile adds the database `app` of the sample server (never the one the
# tests reset). At most 6 in total (cost rule, CLD-013). The scale-to-zero profile has ONLY the database `app` (serverless,
# CLD-090): no test databases, so -Databases other than the default 1 is refused.
function Get-EnvDatabaseNames {
    param([string]$ProfileName, [int]$Databases)
    if ($ProfileName -eq 'scale-to-zero') {
        if ($Databases -ne 1) { throw 'Profile scale-to-zero has only the serverless database app (no db1..dbN): do not pass -Databases. Nothing was created.' }
        return @('app')
    }
    if ($Databases -lt 1) { throw 'At least one database.' }
    $max = if ($ProfileName -eq 'hosting') { 5 } else { 6 }
    if ($Databases -gt $max) {
        if ($ProfileName -eq 'hosting') { throw 'Profile hosting uses one more database (app, for the sample server): at most 5 test databases, 6 in total.' }
        throw 'At most 6 databases per environment.'
    }
    $names = @(1..$Databases | ForEach-Object { "db$_" })
    if ($ProfileName -eq 'hosting') { $names += 'app' }
    return $names
}

function Resolve-EnvLocation([string]$Location) {
    if (-not $Location) {
        throw 'No region is chosen yet: pass -Location <region> (for example the name `az account list-locations` prints) or set the environment variable MCPTASKS_AZURE_LOCATION.'
    }
    if ($Location -cnotmatch '^[a-z0-9]{3,30}$') { throw "Invalid location '$Location': use the region name, lower case, for example westeurope." }
    return $Location
}

# ---- cost ----------------------------------------------------------------------------------------------------

# Usage of an environment for the cost estimate (list prices of prices.json). Hosting: the sample server at its
# minimum of 2 replicas (0.5 vCPU, 1 GiB), the environment, the app database. -OneOff adds the migrate job (5 min)
# and a generous 10 000 Key Vault operations, which happen once.
#
# -Registry (the registry of the build route, CLD-056) adds the Basic container registry, billed per day: a period
# (-OneOff) counts every started day (at least one), an hourly figure 1/24 of a day.
#
# -ServiceBus (CLD-067): the Standard namespace, per started hour; with the hosting profile two namespaces (the tests'
# and the sample server's own), so twice the hours.
function New-EnvUsage {
    param([string]$ProfileName, [int]$Databases, [string]$Sku, [double]$Hours, [switch]$OneOff, [switch]$Registry, [switch]$ServiceBus)
    # scale-to-zero (CLD-092): the one database is serverless, priced per ACTIVE hour (counted active the whole period: a safe
    # over-estimate), and the app has ONE replica (at most one, maxReplicas 1; counted running the whole period).
    $serverless = ($ProfileName -eq 'scale-to-zero')
    $dbs = @(Get-EnvDatabaseNames -ProfileName $ProfileName -Databases $Databases | ForEach-Object {
            $d = [pscustomobject]@{ name = $_; sku = $Sku; hours = $Hours }
            if ($serverless) { $d | Add-Member -NotePropertyName serverless -NotePropertyValue $true }
            $d })
    $apps = @(); $envHours = 0; $kvOps = 0
    if (Test-EnvHosting $ProfileName) {
        $apps += [pscustomobject]@{ name = 'sample'; replicas = $(if ($serverless) { 1 } else { 2 }); vcpu = 0.5; memoryGiB = 1; activeMinutes = $Hours * 60.0 }
        if ($OneOff) {
            $apps += [pscustomobject]@{ name = 'migrate'; replicas = 1; vcpu = 0.25; memoryGiB = 0.5; activeMinutes = 5 }
            $kvOps = 10000
        }
        $envHours = $Hours
    }
    $regDays = 0.0
    if ($Registry) { $regDays = if ($OneOff) { [math]::Max(1.0, [math]::Ceiling($Hours / 24.0)) } else { $Hours / 24.0 } }
    $sbHours = 0.0
    if ($ServiceBus) { $sbHours = $Hours * $(if (Test-EnvHosting $ProfileName) { 2 } else { 1 }) }
    return [pscustomobject]@{ databases = $dbs; containerApps = $apps; environmentHours = $envHours; keyVaultOperations = $kvOps; containerRegistryDays = $regDays; serviceBusHours = $sbHours; runnerMinutes = 0 }
}

# Pure. PerHourUsd: one billed hour of everything that runs. PeriodUsd: the whole expiry period plus the one-off
# items. Both are list-price estimates (databases per started hour, each separately).
function Get-EnvCost {
    param([string]$ProfileName, [int]$Databases, [string]$Sku, [int]$ExpiresHours, [object]$Prices, [switch]$Registry, [switch]$ServiceBus)
    $hour = Get-RunCostEstimate -Usage (New-EnvUsage -ProfileName $ProfileName -Databases $Databases -Sku $Sku -Hours 1 -Registry:$Registry -ServiceBus:$ServiceBus) -Prices $Prices
    $period = Get-RunCostEstimate -Usage (New-EnvUsage -ProfileName $ProfileName -Databases $Databases -Sku $Sku -Hours $ExpiresHours -OneOff -Registry:$Registry -ServiceBus:$ServiceBus) -Prices $Prices
    return [pscustomobject]@{ PerHourUsd = $hour.AzureUsd; PeriodUsd = $period.AzureUsd; Lines = $period.Lines }
}

# Pure. Estimate of what an environment of this age has cost so far (at least one started hour).
function Get-EnvCostSoFar {
    param([string]$ProfileName, [int]$Databases, [string]$Sku, [double]$AgeHours, [object]$Prices, [switch]$Registry, [switch]$ServiceBus)
    $h = [math]::Max(1.0, $AgeHours)
    return (Get-RunCostEstimate -Usage (New-EnvUsage -ProfileName $ProfileName -Databases $Databases -Sku $Sku -Hours $h -OneOff -Registry:$Registry -ServiceBus:$ServiceBus) -Prices $Prices).AzureUsd
}

# Pure (CLD-092). Estimate per month of a scale-to-zero environment that is idle (the app at zero replicas, the database
# paused): the storage of the database at its maximum size (2 GB x sqlServerless.storagePerGbMonth), plus 30 registry days when
# the registry of the build route exists. The Storage account of the busy marker (a few cents a month) is not counted.
function Get-EnvIdleMonthUsd {
    param([object]$Prices, [switch]$Registry)
    $usd = 2.0 * [double]$Prices.sqlServerless.storagePerGbMonth
    if ($Registry) { $usd += 30.0 * [double]$Prices.containerRegistry.basicPerDay }
    return [math]::Round($usd, 4)
}

# ---- plan and tags -------------------------------------------------------------------------------------------

function Get-EnvPlan {
    param([string]$Name, [string]$ProfileName, [int]$Databases, [string]$Sku, [int]$ExpiresHours, [object]$Prices, [datetime]$Now = [datetime]::UtcNow, [switch]$Registry,
        [switch]$ServiceBus)
    $runId = Get-EnvRunId $Name
    $all = @(Get-EnvDatabaseNames -ProfileName $ProfileName -Databases $Databases)
    if ($Registry -and -not (Test-EnvHosting $ProfileName)) { throw 'A container registry is only used by the hosting profile.' }
    return [pscustomobject]@{
        Name = $Name; RunId = $runId; Names = (Get-RunNames $runId); Profile = $ProfileName; Registry = [bool]$Registry
        ServiceBus = [bool]$ServiceBus
        TestDatabases = @($all | Where-Object { $_ -cne 'app' }); AllDatabases = $all
        Sku = $Sku; ExpiresHours = $ExpiresHours; CreatedUtc = $Now.ToUniversalTime()
        ExpiresUtc = $Now.ToUniversalTime().AddHours($ExpiresHours)
        Cost = (Get-EnvCost -ProfileName $ProfileName -Databases $Databases -Sku $Sku -ExpiresHours $ExpiresHours -Prices $Prices -Registry:$Registry -ServiceBus:$ServiceBus)
        IdleMonthUsd = $(if ($ProfileName -eq 'scale-to-zero') { Get-EnvIdleMonthUsd -Prices $Prices -Registry:$Registry } else { $null })
    }
}

# The extra tags of the group (main.bicep adds purpose, run-id, expires, owner). Values are not secrets.
function New-EnvTags($Plan) {
    $tags = @{
        'env-name'      = $Plan.Name
        'created'       = $Plan.CreatedUtc.ToString('yyyy-MM-ddTHH:mm:ssZ')
        'env-profile'   = $Plan.Profile
        'env-databases' = [string]@($Plan.TestDatabases).Count
        'env-sku'       = $Plan.Sku
    }
    if ($Plan.Registry) { $tags['env-registry'] = 'acr' }   # Show-AzureEnv counts the registry in the cost so far
    if ($Plan.ServiceBus) { $tags['env-servicebus'] = 'on' } # ... and the Service Bus namespace
    return $tags
}

function Format-EnvPlan {
    param($Plan, [string]$Location)
    $c = $Plan.Cost
    $lines = @()
    $lines += "Environment '$($Plan.Name)'  profile: $($Plan.Profile)  region: $Location"
    $lines += "  resource group : $($Plan.Names.ResourceGroup)"
    $lines += "  SQL server     : $($Plan.Names.SqlServer)"
    if ($Plan.Profile -eq 'scale-to-zero') {
        $lines += "  databases      : app  (serverless GP_S_Gen5_1, auto-pause after 15 min, minimum 0.5 vCore; pauses when idle)"
        $lines += "  scale to zero  : the sample server scales to zero replicas and wakes on a call (at most 1 replica); busy marker queue 'busy' in Storage account $($Plan.Names.StorageAccount) (no shared key); nothing polls the database for scaling"
    }
    else { $lines += "  databases      : $(@($Plan.AllDatabases) -join ', ')  ($($Plan.Sku) each)" }
    if (Test-EnvHosting $Plan.Profile) {
        $lines += "  hosting        : Container Apps environment, sample server ($(if ($Plan.Profile -eq 'scale-to-zero') { 'scales to zero, 1 replica at most' } else { '2 replicas' })), migrate job"
        $lines += "  key ring       : Key Vault $($Plan.Names.KeyVault), key and managed identity (the key ring is wrapped)"
        if ($Plan.Registry) {
            $lines += "  image          : built IN Azure (az acr build) into the container registry $($Plan.Names.Registry) (Basic, no admin user, pulled by the managed identity with AcrPull)"
        }
        else { $lines += "  image          : external (-Image), no registry is created" }
        $lines += "  sample store   : sqlserver$(if ($Plan.ServiceBus) { ', with the signal broker (Service Bus)' } else { ', polling (no broker)' })"
    }
    if ($Plan.ServiceBus) {
        $lines += "  service bus    : $($Plan.Names.ServiceBus) (Standard, local auth off), queues work and signals and the pairs work-1/signals-1 ... work-16/signals-16; Data Sender and Data Receiver for you"
        if ($Plan.Profile -eq 'hosting') { $lines += "  app broker     : $($Plan.Names.AppServiceBus), the sample server's own namespace (never shared with the tests), queues work and signals, the same roles for the managed identity" }
    }
    $lines += "  tags           : purpose=$($script:EnvPurpose), owner=<your signed-in account>, env-name, expires, created, run-id"
    $lines += "  expires (UTC)  : $($Plan.ExpiresUtc.ToString('yyyy-MM-dd HH:mm')) ($($Plan.ExpiresHours) h from now; a reminder, see SETUP.md for the sweeper)"
    $lines += ('  ESTIMATED COST : {0:N4} USD per hour, {1:N4} USD for the {2} h expiry period (list prices of prices.json, an estimate, not a bill)' -f $c.PerHourUsd, $c.PeriodUsd, $Plan.ExpiresHours)
    foreach ($l in $c.Lines) { $lines += ('                   {0,-45} {1,8:N4} USD' -f $l.Item, $l.Usd) }
    if ($null -ne $Plan.IdleMonthUsd) {
        $lines += ('  IDLE PER MONTH : about {0:N2} USD while the app is at zero replicas and the database is paused (estimate: database storage 2 GB{1}; the Storage account of the marker, a few cents, is not counted; the figures above assume the database active the whole time)' -f $Plan.IdleMonthUsd, $(if ($Plan.Registry) { ' plus 30 days of the registry' } else { '' }))
    }
    return $lines
}

# ---- confirmation --------------------------------------------------------------------------------------------

# Returns $true when -Yes, or when the reader returns y or yes. Testable with a reader script block.
function Confirm-EnvAction {
    param([string]$Prompt, [switch]$Yes, [scriptblock]$Reader = { Read-Host })
    if ($Yes) { Write-Host "$Prompt y (-Yes)"; return $true }
    Write-Host $Prompt -NoNewline
    Write-Host ' ' -NoNewline
    $answer = & $Reader
    return ([string]$answer -imatch '^\s*(y|yes)\s*$')
}

# ---- the secrets file ----------------------------------------------------------------------------------------

# <repo>/.secrets/azure-env-<name>.json (the folder is gitignored).
function Get-EnvSecretsPath {
    param([string]$Name, [string]$Root = $script:EnvRepoRoot)
    Assert-EnvName $Name
    return (Join-Path (Join-Path $Root '.secrets') "azure-env-$Name.json")
}

# Restricts the file to the current user. Returns a sentence that says what was done (printed, no secret).
function Protect-SecretFile([string]$Path) {
    try {
        if ($env:OS -eq 'Windows_NT') {
            $acl = Get-Acl -LiteralPath $Path
            $acl.SetAccessRuleProtection($true, $false)
            foreach ($r in @($acl.Access)) { [void]$acl.RemoveAccessRule($r) }
            $me = [Security.Principal.WindowsIdentity]::GetCurrent().User
            $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($me, 'FullControl', 'Allow')))
            Set-Acl -LiteralPath $Path -AclObject $acl
            return 'access restricted to your Windows account (inheritance removed)'
        }
        & chmod 600 $Path
        if ($LASTEXITCODE -ne 0) { throw 'chmod failed' }
        return 'mode 600 (owner read and write only)'
    }
    catch { return "WARNING: could not restrict the file to your account ($($_.Exception.Message)); protect it yourself" }
}

function New-EnvConnectionString([string]$Fqdn, [string]$Database, [string]$Login, [string]$Password) {
    return "Server=tcp:$Fqdn,1433;Initial Catalog=$Database;User ID=$Login;Password=$Password;Encrypt=True;TrustServerCertificate=False;Connection Timeout=60;"
}

# Writes the document as JSON, creating the file empty and restricting it BEFORE the secret is written.
# Prints nothing; returns the sentence of Protect-SecretFile.
function Save-EnvSecrets {
    param([string]$Path, [object]$Document)
    $dir = Split-Path $Path -Parent
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    [IO.File]::WriteAllText($Path, '', (New-Object Text.UTF8Encoding($false)))
    $how = Protect-SecretFile $Path
    [IO.File]::WriteAllText($Path, (($Document | ConvertTo-Json -Depth 6) + "`n"), (New-Object Text.UTF8Encoding($false)))
    return $how
}

# The three values the load measurement needs from the secrets file of a hosting environment with Service Bus.
# A missing one is named (names only, never values) with the top-level key names of the file.
function Read-LoadSecrets {
    param([string]$Path)
    $s = Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json
    $keys = @($s.PSObject.Properties.Name)
    $sb = $s.PSObject.Properties['serviceBus']; $ad = $s.PSObject.Properties['appDatabase']
    $r = [ordered]@{
        BaseUrl = if ($s.PSObject.Properties['baseUrl']) { [string]$s.baseUrl } else { '' }
        AppNs   = if ($sb -and $sb.Value.PSObject.Properties['appNamespace']) { [string]$sb.Value.appNamespace } else { '' }
        Conn    = if ($ad -and $ad.Value.PSObject.Properties['connectionString']) { [string]$ad.Value.connectionString } else { '' }
        SqlName = if ($s.PSObject.Properties['server']) { ([string]$s.server).Split('.')[0] } else { '' }
    }
    $missing = @(@{ N = 'baseUrl'; V = $r.BaseUrl }, @{ N = 'serviceBus.appNamespace'; V = $r.AppNs }, @{ N = 'appDatabase.connectionString'; V = $r.Conn } | Where-Object { -not $_.V } | ForEach-Object { $_.N })
    if ($missing.Count -gt 0) { throw "The secrets file lacks: $($missing -join ', '). Top-level keys present: $($keys -join ', ')." }
    return $r
}

# The copy-paste lines that read the file (PowerShell). The connection string never appears in the console.
function Get-EnvLoadCommands {
    param([string]$Path, [int]$Count = 1)
    $q = $Path.Replace("'", "''")
    $lines = @()
    for ($i = 0; $i -lt $Count; $i++) {
        $lines += "`$env:MCPTASKS_SQLSERVER_CONNECTION = (Get-Content -Raw -LiteralPath '$q' | ConvertFrom-Json).databases[$i].connectionString   # db$($i + 1)"
    }
    return $lines
}

# Names of the environments that have a local secrets file (names only, never content).
function Get-LocalEnvNames {
    param([string]$Root = $script:EnvRepoRoot)
    $dir = Join-Path $Root '.secrets'
    if (-not (Test-Path -LiteralPath $dir)) { return @() }
    return @(Get-ChildItem -LiteralPath $dir -Filter 'azure-env-*.json' -File | ForEach-Object {
            $n = $_.BaseName.Substring('azure-env-'.Length)
            if (Test-EnvName $n) { $n }
        })
}

# Saves the named process environment variables so that a script can put secrets there for the scripts it calls
# and restore the caller's values afterwards (a script run in the developer's shell shares its environment).
function Save-EnvVars([string[]]$Names) {
    $saved = @{}
    foreach ($n in $Names) { $saved[$n] = [Environment]::GetEnvironmentVariable($n, 'Process') }
    return $saved
}
function Restore-EnvVars([hashtable]$Saved) {
    foreach ($n in $Saved.Keys) { [Environment]::SetEnvironmentVariable($n, $Saved[$n], 'Process') }
}

# ---- az helpers ----------------------------------------------------------------------------------------------

# Runs az for a check: no throw, no error text on the console. With -DryRun only prints the command.
function Invoke-AzProbe {
    param([string[]]$Arguments, [switch]$DryRun)
    if ($DryRun) { Invoke-Az -DryRun -Arguments $Arguments; return [pscustomobject]@{ Exit = 0; Output = '' } }
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $out = & az @Arguments 2>$null; $code = $LASTEXITCODE }
    finally { $ErrorActionPreference = $old }
    return [pscustomobject]@{ Exit = $code; Output = (($out | Out-String).Trim()) }
}

# The signed-in account of az (subscription id and name, user name). Throws a clear message when not logged in.
function Get-EnvAccount {
    param([string]$Subscription = '', [switch]$DryRun)
    $azArgs = @('account', 'show', '--output', 'json')
    if ($Subscription) { $azArgs += @('--subscription', $Subscription) }
    if ($DryRun) {
        Invoke-Az -DryRun -Arguments $azArgs
        return [pscustomobject]@{ Id = '<subscription id>'; Name = '<subscription name>'; User = '<signed-in account>'; UserType = 'user' }
    }
    if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
        throw 'The Azure CLI (az) is not installed. Install it (https://learn.microsoft.com/cli/azure/install-azure-cli) and run `az login`.'
    }
    $r = Invoke-AzProbe -Arguments $azArgs
    if ($r.Exit -ne 0 -or -not $r.Output) {
        if ($Subscription) { throw "Subscription '$Subscription' was not found for the signed-in account (or you are not logged in): run `az login`, then check `az account list --output table`." }
        throw 'Not logged in to Azure: run `az login` (and `az account set --subscription <name or id>` to choose the subscription).'
    }
    $a = $r.Output | ConvertFrom-Json
    return [pscustomobject]@{ Id = [string]$a.id; Name = [string]$a.name; User = [string]$a.user.name; UserType = [string]$a.user.type }
}

function Set-EnvSubscription {
    param([string]$Subscription, [switch]$DryRun)
    if (-not $Subscription) { return }
    Invoke-Az -DryRun:$DryRun -Arguments @('account', 'set', '--subscription', $Subscription)
}

# ---- prerequisites -------------------------------------------------------------------------------------------

# -Registry: the build route (no -Image) also needs Microsoft.ContainerRegistry.
function Get-EnvRequiredProviders([string]$ProfileName, [switch]$Registry, [switch]$ServiceBus, [switch]$Monitoring) {
    $p = @('Microsoft.Sql')
    if ($Monitoring) { $p += 'Microsoft.Insights' }   # Application Insights, action group, alert rules (CLD-077)
    if (Test-EnvHosting $ProfileName) { $p += @('Microsoft.App', 'Microsoft.OperationalInsights', 'Microsoft.KeyVault', 'Microsoft.ManagedIdentity') }
    if ($ProfileName -eq 'scale-to-zero') { $p += 'Microsoft.Storage' }   # the busy-marker account (CLD-087)
    if ($Registry) { $p += 'Microsoft.ContainerRegistry' }
    if ($ServiceBus) { $p += 'Microsoft.ServiceBus' }
    return $p
}

# Pure (CLD-068). The identity that gets the Service Bus data roles is the signed-in account itself:
# its type from `az account show` and the object id that `az ad signed-in-user show` (a user) or
# `az ad sp show --id <application id>` (a service principal) returned ('' when Graph could not be read).
# Returns { Id; Type } or $null when no object id is known (Start then asks for -DataPrincipalId).
function ConvertTo-DataPrincipal {
    param([string]$UserType, [string]$ObjectId)
    $id = ([string]$ObjectId).Trim()
    if ($id -notmatch '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$') { return $null }
    $type = if ($UserType -in 'servicePrincipal', 'managedIdentity') { 'ServicePrincipal' } else { 'User' }
    return [pscustomobject]@{ Id = $id.ToLowerInvariant(); Type = $type }
}

# Reads the object id of the signed-in account from Microsoft Graph, quietly. -Override (Start -DataPrincipalId) wins.
function Get-EnvDataPrincipal {
    param([object]$Account, [string]$Override = '', [switch]$DryRun)
    if ($Override) {
        $p = ConvertTo-DataPrincipal -UserType $Account.UserType -ObjectId $Override
        if (-not $p) { throw "-DataPrincipalId '$Override' is not an object id (GUID)." }
        return $p
    }
    $isSp = ($Account.UserType -in 'servicePrincipal', 'managedIdentity')
    $azArgs = if ($isSp) { @('ad', 'sp', 'show', '--id', $Account.User, '--query', 'id', '--output', 'tsv') } else { @('ad', 'signed-in-user', 'show', '--query', 'id', '--output', 'tsv') }
    if ($DryRun) {
        Invoke-AzProbe -DryRun -Arguments $azArgs | Out-Null
        return [pscustomobject]@{ Id = '<your object id>'; Type = $(if ($isSp) { 'ServicePrincipal' } else { 'User' }) }
    }
    $r = Invoke-AzProbe -Arguments $azArgs
    $p = ConvertTo-DataPrincipal -UserType $Account.UserType -ObjectId $(if ($r.Exit -eq 0) { $r.Output } else { '' })
    if (-not $p) { throw 'Could not read your object id from Microsoft Graph (needed for the Service Bus data roles). Pass it with -DataPrincipalId <object id> (az ad signed-in-user show --query id --output tsv). Nothing was created.' }
    return $p
}

# Pure (CLD-058). The values to try as `az role assignment list --assignee`, best first, from the account of
# `az account show` (type and user.name) and the optional JSON of `az ad signed-in-user show` (id, userPrincipalName;
# empty or unparsable when Microsoft Graph could not be reached). The object id is the form that always works for a
# user; the account name alone can fail (`--assignee <signed-in account>` returns an error for some accounts,
# even with Owner). A service principal (or managed identity) signs in with its application id, which is
# its user.name. The result has no duplicates and no empty value.
function Get-RoleAssigneeCandidates {
    param([string]$UserType, [string]$UserName, [string]$GraphJson = '')
    $c = @()
    if ($UserType -in 'servicePrincipal', 'managedIdentity') { if ($UserName) { $c += $UserName }; return @($c) }
    $g = $null
    if ($GraphJson) { try { $g = $GraphJson | ConvertFrom-Json } catch { $g = $null } }
    if ($g) {
        if ($g.PSObject.Properties['id'] -and $g.id) { $c += [string]$g.id }
        if ($g.PSObject.Properties['userPrincipalName'] -and $g.userPrincipalName) { $c += [string]$g.userPrincipalName }
    }
    if ($UserName) { $c += $UserName }
    return @($c | Select-Object -Unique)
}

# The role names of the signed-in account on the subscription: asks Microsoft Graph quietly for the object id
# (a failure is not an error), then lists the assignments with each candidate until one answers. Advisory only:
# returns an empty list when nothing could be read.
function Get-EnvRoleNames {
    param([object]$Account, [switch]$DryRun)
    $listArgs = { param($who) @('role', 'assignment', 'list', '--assignee', $who, '--include-inherited', '--scope', "/subscriptions/$($Account.Id)", '--query', '[].roleDefinitionName', '--output', 'tsv') }
    if ($DryRun) {
        Invoke-AzProbe -DryRun -Arguments @('ad', 'signed-in-user', 'show', '--query', '{id:id,userPrincipalName:userPrincipalName}', '--output', 'json') | Out-Null
        Invoke-AzProbe -DryRun -Arguments (& $listArgs '<your object id>') | Out-Null
        return @()
    }
    $graph = ''
    if ($Account.UserType -notin 'servicePrincipal', 'managedIdentity') {
        $g = Invoke-AzProbe -Arguments @('ad', 'signed-in-user', 'show', '--query', '{id:id,userPrincipalName:userPrincipalName}', '--output', 'json')
        if ($g.Exit -eq 0) { $graph = $g.Output }
    }
    foreach ($who in Get-RoleAssigneeCandidates -UserType $Account.UserType -UserName $Account.User -GraphJson $graph) {
        $r = Invoke-AzProbe -Arguments (& $listArgs $who)
        if ($r.Exit -eq 0 -and $r.Output) {
            return @($r.Output -split "\r?\n" | ForEach-Object { $_.Trim() } | Where-Object { $_ } | Select-Object -Unique)
        }
    }
    return @()
}

# Pure. Roles of the signed-in account (names, may be empty when they could not be read) -> advice.
# database: Contributor (or Owner) is enough. hosting: also needs to create a role assignment (Key Vault role for
# the managed identity), so Owner, User Access Administrator or Role Based Access Control Administrator.
#
# -ServiceBus (CLD-068): the Service Bus data roles are Azure role assignments, so the database profile then needs the
# same right as hosting.
function Get-PermissionAdvice {
    param([string[]]$Roles, [string]$ProfileName, [switch]$ServiceBus)
    $r = @($Roles | Where-Object { $_ })
    $needsAssign = ((Test-EnvHosting $ProfileName) -or $ServiceBus)
    if ($r.Count -eq 0) {
        return [pscustomobject]@{ Level = 'unknown'; Message = "Could not read your role assignments: make sure you have Contributor ($(if ($needsAssign) { 'and a role that can create role assignments (Key Vault role, AcrPull for the built image, the Service Bus data roles), for example Owner or User Access Administrator' } else { 'that is enough for the database profile' })) on the subscription." }
    }
    $createsAssignments = @($r | Where-Object { $_ -in 'Owner', 'User Access Administrator', 'Role Based Access Control Administrator' }).Count -gt 0
    $canCreate = @($r | Where-Object { $_ -in 'Owner', 'Contributor' }).Count -gt 0
    if (-not (Test-EnvHosting $ProfileName) -and $ServiceBus) {
        if ($createsAssignments -and $canCreate) { return [pscustomobject]@{ Level = 'ok'; Message = '' } }
        return [pscustomobject]@{ Level = 'warn'; Message = "Roles found: $($r -join ', '). -WithServiceBus assigns the roles Azure Service Bus Data Sender and Data Receiver to you, which needs Contributor (or Owner) and Owner, User Access Administrator or Role Based Access Control Administrator on the subscription." }
    }
    if (Test-EnvHosting $ProfileName) {
        if ($createsAssignments -and $canCreate) { return [pscustomobject]@{ Level = 'ok'; Message = '' } }
        if ($createsAssignments -and -not $canCreate) { return [pscustomobject]@{ Level = 'warn'; Message = "Roles found: $($r -join ', '). Profile hosting also needs Contributor (or Owner) to create the resources." } }
        return [pscustomobject]@{ Level = 'warn'; Message = "Roles found: $($r -join ', '). Profile hosting assigns a Key Vault role (and, when the image is built in Azure, the AcrPull role of the registry) to the managed identity of the sample server, which needs Owner or User Access Administrator (or Role Based Access Control Administrator) on the subscription. Contributor is not enough; use -Profile database or ask for the role. A custom role that can write role assignments also works." }
    }
    if ($canCreate) { return [pscustomobject]@{ Level = 'ok'; Message = '' } }
    return [pscustomobject]@{ Level = 'warn'; Message = "Roles found: $($r -join ', '). Profile database needs Contributor (or Owner) on the subscription." }
}

# Checks what Start needs. Returns { Account; Errors; Warnings }. With -DryRun it prints the az commands it would run
# and calls nothing. Errors stop Start; warnings are printed.
function Test-EnvPrerequisites {
    param([string]$ProfileName, [string]$Subscription = '', [switch]$DryRun, [switch]$Registry, [switch]$ServiceBus, [switch]$Monitoring)
    $errors = @(); $warnings = @()
    $account = Get-EnvAccount -Subscription $Subscription -DryRun:$DryRun
    $bicep = Invoke-AzProbe -Arguments @('bicep', 'version') -DryRun:$DryRun
    if ($bicep.Exit -ne 0) { $errors += 'Bicep is not available to the Azure CLI: run `az bicep install` (the template is compiled by az).' }
    foreach ($ns in Get-EnvRequiredProviders $ProfileName -Registry:$Registry -ServiceBus:$ServiceBus -Monitoring:$Monitoring) {
        $p = Invoke-AzProbe -DryRun:$DryRun -Arguments @('provider', 'show', '--namespace', $ns, '--query', 'registrationState', '--output', 'tsv')
        if (-not $DryRun -and $p.Output -ne 'Registered') {
            $errors += "Resource provider $ns is not registered (state: $(if ($p.Output) { $p.Output } else { 'unknown' })): run `az provider register --namespace $ns --wait` (needs Contributor)."
        }
    }
    $names = @(Get-EnvRoleNames -Account $account -DryRun:$DryRun)   # advisory: quiet when Graph or the list fails (CLD-058)
    if (-not $DryRun) {
        $advice = Get-PermissionAdvice -Roles $names -ProfileName $ProfileName -ServiceBus:$ServiceBus
        if ($advice.Level -ne 'ok') { $warnings += $advice.Message }
    }
    return [pscustomobject]@{ Account = $account; Errors = $errors; Warnings = $warnings }
}

# ---- the image: built in Azure (CLD-056) -----------------------------------------------------------------------

$script:EnvImageRepository = 'mcptasks-sample-server'
$script:EnvDockerfile = 'samples/McpTasks.Sample.Server/Dockerfile'

# Pure. <login server>/mcptasks-sample-server:<run id>. The tag is the run ID (valid tag characters, one image per run).
function Get-EnvImageReference([string]$LoginServer, [string]$RunId) {
    Assert-RunId $RunId
    return "$LoginServer/$($script:EnvImageRepository):$RunId"
}

# What the Dockerfile COPYs, and nothing else. The repository root has no .dockerignore, so uploading it would send
# every bin and obj folder, the gitignored .secrets (the SQL password of your environments), the local scripts and
# the documentation to Azure. The script copies only these into a temporary folder and builds that.
$script:BuildContextFiles = @('global.json', 'Directory.Build.props', 'Directory.Packages.props', '.editorconfig', 'README.md')
$script:BuildContextTrees = @('src', 'samples')
$script:BuildContextSkipDirs = @('bin', 'obj', 'node_modules', '.vs', '.git', 'TestResults', 'artifacts')

function Test-BuildContextSkipFile([string]$FileName) {
    return ($FileName -like '.env' -or $FileName -like '.env.*' -or $FileName -like '*.local.json' -or $FileName -like '*.private.*' -or $FileName -like '*.user')
}

function Copy-BuildContextTree([string]$From, [string]$To) {
    New-Item -ItemType Directory -Path $To -Force | Out-Null
    foreach ($item in @(Get-ChildItem -LiteralPath $From -Force)) {
        if ($item.PSIsContainer) {
            if ($script:BuildContextSkipDirs -contains $item.Name) { continue }
            Copy-BuildContextTree $item.FullName (Join-Path $To $item.Name)
        }
        elseif (-not (Test-BuildContextSkipFile $item.Name)) {
            Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $To $item.Name)
        }
    }
}

# Copies the build context of the sample server image into $Destination (created). Throws when a file the
# Dockerfile needs is missing.
function New-EnvBuildContext {
    param([string]$Destination, [string]$Root = $script:EnvRepoRoot)
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    foreach ($f in $script:BuildContextFiles) {
        $src = Join-Path $Root $f
        if (-not (Test-Path -LiteralPath $src)) { throw "Build context: $f is missing in $Root (the Dockerfile copies it)." }
        Copy-Item -LiteralPath $src -Destination (Join-Path $Destination $f)
    }
    foreach ($d in $script:BuildContextTrees) {
        $src = Join-Path $Root $d
        if (-not (Test-Path -LiteralPath $src)) { throw "Build context: folder $d is missing in $Root (the Dockerfile copies it)." }
        Copy-BuildContextTree $src (Join-Path $Destination $d)
    }
    if (-not (Test-Path -LiteralPath (Join-Path $Destination $script:EnvDockerfile))) { throw "Build context: $($script:EnvDockerfile) is missing." }
    return $Destination
}

# Builds the image IN Azure (`az acr build`): the staged context is uploaded, built and pushed by the registry's own
# task, so no Docker on this machine and no registry credential are used (your own az login is). Streams the build log.
function Invoke-EnvImageBuild {
    param([string]$Registry, [string]$Image, [string]$Root = $script:EnvRepoRoot, [switch]$DryRun)
    $tag = $Image.Substring($Image.IndexOf('/') + 1)   # <repository>:<tag> without the login server
    if ($DryRun) {
        Write-Host "[dry-run] stage the build context (global.json, Directory.*.props, .editorconfig, README.md, src/, samples/ without bin, obj, secrets) in a temporary folder"
        Invoke-Az -DryRun -Arguments @('acr', 'build', '--registry', $Registry, '--image', $tag, '--file', $script:EnvDockerfile, '<staged build context>')
        return
    }
    $ctx = Join-Path ([IO.Path]::GetTempPath()) ('mcptasks-acr-' + [guid]::NewGuid().ToString('N'))
    $oldEnc = $env:PYTHONIOENCODING
    try {
        [void](New-EnvBuildContext -Destination $ctx -Root $Root)
        # az streams the build log; the Windows console code page makes its Python raise on non-ASCII log lines.
        $env:PYTHONIOENCODING = 'utf-8'
        & az acr build --registry $Registry --image $tag --file $script:EnvDockerfile $ctx | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "az acr build failed (exit code $LASTEXITCODE). See SETUP.md section 20.8 (ACR tasks blocked, role, build errors)." }
    }
    finally {
        $env:PYTHONIOENCODING = $oldEnc
        if (Test-Path -LiteralPath $ctx) { Remove-Item -LiteralPath $ctx -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# ---- dev groups: what may be deleted -------------------------------------------------------------------------

# Pure. `az group list` objects -> the groups of the environments of THIS owner: purpose=mcptasks-dev, the owner
# tag equals the signed-in account (case-insensitive), env-name valid, and the group is named for it.
function Get-OwnedDevGroups {
    param([object[]]$Groups, [string]$Owner)
    $found = @()
    foreach ($g in @($Groups | Where-Object { $_ })) {
        $t = $g.tags
        if (-not $t -or $t.purpose -cne $script:EnvPurpose) { continue }
        if (-not $Owner -or [string]$t.owner -ine $Owner) { continue }
        $n = [string]$t.'env-name'
        if (-not (Test-EnvName $n) -or $g.name -cne "rg-mcptasks-dev-$n") { continue }
        $found += $g
    }
    return $found
}

# Pure. Throws unless the group may be deleted by Stop-AzureEnv.ps1 for this name and owner: a CI group, an
# untagged group or a group of someone else is refused. Returns nothing.
function Assert-DevGroupDeletable {
    param([object]$Group, [string]$Name, [string]$Owner)
    $expected = "rg-mcptasks-dev-$Name"
    if ($Group.name -cne $expected) { throw "Refusing: group '$($Group.name)' is not $expected." }
    $t = $Group.tags
    if (-not $t -or $t.purpose -cne $script:EnvPurpose) {
        throw "Refusing to delete ${expected}: it does not carry the tag purpose=$($script:EnvPurpose) (a CI group or a foreign group is never deleted by this script)."
    }
    if ([string]$t.'env-name' -cne $Name) { throw "Refusing to delete ${expected}: its tag env-name is not '$Name'." }
    if (-not $Owner -or [string]$t.owner -ine $Owner) { throw "Refusing to delete ${expected}: it belongs to another owner than the signed-in account." }
}

# ---- show ----------------------------------------------------------------------------------------------------

function ConvertTo-UtcDate([string]$Text) {
    $d = [datetime]::MinValue
    $ok = [datetime]::TryParse($Text, [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$d)
    if ($ok) { return $d }
    return $null
}

# Pure. One group -> a row for Show-AzureEnv (never an error for a missing or odd tag).
function Get-EnvRow {
    param([object]$Group, [datetime]$Now, [object]$Prices)
    $t = $Group.tags
    $expires = ConvertTo-UtcDate ([string]$t.expires)
    $created = ConvertTo-UtcDate ([string]$t.created)
    $age = $null; $cost = $null
    $profileName = [string]$t.'env-profile'
    $dbCount = 0; [void][int]::TryParse([string]$t.'env-databases', [ref]$dbCount)
    $sku = [string]$t.'env-sku'
    if ($created) { $age = [math]::Round(($Now.ToUniversalTime() - $created).TotalHours, 1) }
    if ($null -ne $age -and ($profileName -eq 'scale-to-zero' -or ($profileName -in 'database', 'hosting' -and $dbCount -ge 1)) -and $sku -in 'S0', 'S1', 'S2') {
        $hasRegistry = ((Test-EnvHosting $profileName) -and [string]$t.'env-registry' -ceq 'acr')
        $hasSb = ([string]$t.'env-servicebus' -ceq 'on')
        $cost = Get-EnvCostSoFar -ProfileName $profileName -Databases $(if ($profileName -eq 'scale-to-zero') { 1 } else { $dbCount }) -Sku $sku -AgeHours $age -Prices $Prices -Registry:$hasRegistry -ServiceBus:$hasSb
    }
    $warn = @()
    $name = [string]$t.'env-name'
    if (-not $expires) { $warn += 'no readable expires tag' }
    elseif ($expires -lt $Now.ToUniversalTime()) {
        $over = [math]::Round(($Now.ToUniversalTime() - $expires).TotalHours, 1)
        $warn += "PAST EXPIRY by $over h: drop it with Stop-AzureEnv.ps1 -Name $name (the sweeper may delete it 12 h after expiry, only when it runs in this subscription)"
    }
    if ($null -ne $age -and $age -gt 24) { $warn += "running for $age h (more than 24 h): drop it when you are done" }
    return [pscustomobject]@{
        Name = $name; Group = [string]$Group.name; Location = [string]$Group.location; Profile = $profileName
        Databases = $dbCount; Sku = $sku; Expires = $expires; AgeHours = $age; CostSoFarUsd = $cost; Warnings = $warn
    }
}

function Get-EnvPrices {
    return (Get-Content (Join-Path $script:EnvRepoRoot 'deploy/azure/prices.json') -Raw | ConvertFrom-Json)
}

# The line that READS the Service Bus namespace from the secrets file into the variable of the Azure tests (CLD-070).
# The value is not a secret; the line has the same shape as Get-EnvLoadCommands.
function Get-EnvServiceLoadCommands {
    param([string]$Path, [switch]$ServiceBus)
    $q = $Path.Replace("'", "''")
    $lines = @()
    if ($ServiceBus) {
        $lines += "`$env:MCPTASKS_SERVICEBUS_NAMESPACE = (Get-Content -Raw -LiteralPath '$q' | ConvertFrom-Json).serviceBus.namespace"
    }
    return $lines
}

# ---- Azure test tier of the signal broker (CLD-070, CLD-071) ---------------------------------------------------------

# Pure. What Invoke-AzureTier.ps1 creates for a tier. The environment expires after 3 hours (the sweeper's safety net);
# RunHours is the planned length of a run for the cost guard.
#   broker: the database profile (one S2 database, like the Azure fast tier) with the Service Bus namespace: the fast
#           subset against Azure SQL, the SQL Server broker tests against the real Service Bus and the Service Bus
#           broker tests. -WithSample: the hosting profile instead, and the sample server on SQL Server with the broker
#           on must become ready; -SystemTests (implies -WithSample): also the system scenarios against it.
function Get-TierDefinition {
    param([ValidateSet('broker')][string]$Tier, [switch]$WithSample, [switch]$SystemTests)
    $sample = ($WithSample -or $SystemTests)
    $hours = if ($SystemTests) { 3 } else { 1 }
    return [pscustomobject]@{ Tier = 'broker'; Profile = $(if ($sample) { 'hosting' } else { 'database' }); Databases = 1; Sku = 'S2'; ServiceBus = $true; WithSample = $sample; SystemTests = [bool]$SystemTests; ExpiresHours = 3; RunHours = $hours }
}

# Pure. A fresh environment name per tier run: t-<tier>-<6 random a-z0-9> (15 characters, a valid environment name).
function New-TierEnvName {
    param([string]$Tier, [string]$Suffix = '')
    if (-not $Suffix) {
        $chars = 'abcdefghijklmnopqrstuvwxyz0123456789'
        $bytes = New-Object byte[] 6
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
        $Suffix = -join ($bytes | ForEach-Object { $chars[$_ % $chars.Length] })
    }
    $n = "t-$Tier-$Suffix"
    Assert-EnvName $n
    return $n
}

# Pure. List-price estimate of one tier run (RunHours of everything, plus the one-off items).
function Get-TierCost {
    param([object]$Definition, [object]$Prices)
    $d = $Definition
    return (Get-EnvCost -ProfileName $d.Profile -Databases $d.Databases -Sku $d.Sku -ExpiresHours $d.RunHours -Prices $Prices -Registry:($d.Profile -eq 'hosting') -ServiceBus:$d.ServiceBus)
}

# Pure. The names Get-TierTestEnv sets (for a dry run, without a secrets file).
function Get-TierTestEnvNames {
    param([string]$Tier, [switch]$SystemTests)
    $n =@('MCPTASKS_SQLSERVER_CONNECTION', 'MCPTASKS_SERVICEBUS_NAMESPACE')
    if ($SystemTests) { $n += @('MCPTASKS_SYSTEM_TARGET', 'MCPTASKS_AZURE_RESOURCE_GROUP', 'MCPTASKS_AZURE_APP_NAME', 'MCPTASKS_AZURE_BASE_URL') }
    return $n
}

# Pure. The environment variables of each test step of a tier, from the secrets document of the environment
# (CLD-070). Returns @{ Tests = <ordered name -> value>; System = <ordered name -> value> (broker only) }.
function Get-TierTestEnv {
    param([string]$Tier, [object]$Secrets)
    $tests = [ordered]@{}
    $system = [ordered]@{}
    # Always the tests' namespace, never serviceBus.appNamespace (the deployed server's own).
    if (-not $Secrets.serviceBus -or -not $Secrets.serviceBus.namespace) { throw 'The secrets file has no Service Bus namespace (was the environment started with -WithServiceBus?).' }
    $tests['MCPTASKS_SQLSERVER_CONNECTION'] = [string]@($Secrets.databases)[0].connectionString
    $tests['MCPTASKS_SERVICEBUS_NAMESPACE'] = [string]$Secrets.serviceBus.namespace
    if ($Secrets.baseUrl) {
        $system['MCPTASKS_SYSTEM_TARGET'] = 'azure'
        $system['MCPTASKS_AZURE_RESOURCE_GROUP'] = [string]$Secrets.resourceGroup
        $system['MCPTASKS_AZURE_APP_NAME'] = [string]$Secrets.appName
        $system['MCPTASKS_AZURE_BASE_URL'] = [string]$Secrets.baseUrl
        $system['MCPTASKS_SQLSERVER_CONNECTION'] = [string]$Secrets.appDatabase.connectionString
    }
    return @{ Tests = $tests; System = $system }
}

# ---- Azure parity run: the same three stages with and without the broker (CLD-073 to CLD-075) ----------------------

# The numbered queue pairs of the tests' namespace (modules/service-bus.bicep, main.bicep: numberedQueuePairs).
$script:ParityQueuePairCount = 16
$script:ParityGroupsFile = 'tests/McpTasks.Durable.SqlServer.Tests/azure-groups.json'

# Pure. What Invoke-AzureParity.ps1 creates for a setup. Both setups are identical except ServiceBus:
# the hosting profile (the sample server for the inspector stage), one S2 database per test process like the Azure fast
# and full tiers (db1 = fast, db2..db5 = g1..g4) plus `app` = 6 databases. RunHours 3 is the planned length (1.5 to 2.5 h,
# billed per started hour); the environment expires after 4 h (the sweeper's safety net).
function Get-ParityDefinition {
    param([ValidateSet('sqlserver', 'broker')][string]$Tier, [string[]]$Groups = @('g1', 'g2', 'g3', 'g4'))
    $g = @($Groups)
    if ($g.Count -lt 1 -or $g.Count -gt 4) { throw "The full stage needs 1 to 4 groups (cost rule), not $($g.Count)." }
    return [pscustomobject]@{
        Tier = $Tier; Profile = 'hosting'; Databases = 1 + $g.Count; Sku = 'S2'; ServiceBus = ($Tier -eq 'broker'); Monitoring = $true   # the parity tier is the production-like one: monitoring on (CLD-077)
        Groups = $g; ExpiresHours = 4; RunHours = 3; RoleWait = ($Tier -eq 'broker')
    }
}

# Pure. A fresh environment name: p-sql-<6 random> or p-sb-<6 random> (valid environment names, at most 16 characters).
function New-ParityEnvName {
    param([ValidateSet('sqlserver', 'broker')][string]$Tier, [string]$Suffix = '')
    $short = @{ sqlserver = 'sql'; broker = 'sb' }[$Tier]
    return (New-TierEnvName -Tier "p-$short" -Suffix $Suffix).Substring(2)   # New-TierEnvName prefixes t-
}

# Pure. The list-price estimate of one parity run (RunHours of everything plus the one-off items; with the image built in
# Azure, so the registry is counted).
function Get-ParityCost {
    param([object]$Definition, [object]$Prices)
    $d = $Definition
    return (Get-EnvCost -ProfileName $d.Profile -Databases $d.Databases -Sku $d.Sku -ExpiresHours $d.RunHours -Prices $Prices -Registry -ServiceBus:$d.ServiceBus)
}

# Pure. Disjoint queue pair sets per test process (broker only): the fast stage gets 4 pairs, the full groups share the
# rest evenly (3 each with 4 groups). No pair is ever used by two processes of the same run, even one after the other.
# Returns an ordered map: fast -> '1,2,3,4', g1 -> '5,6,7', ...
function Get-ParityQueuePairs {
    param([string[]]$Groups, [int]$Total = $script:ParityQueuePairCount, [int]$Fast = 4)
    $g = @($Groups)
    $each = [math]::Floor(($Total - $Fast) / [math]::Max(1, $g.Count))
    if ($each -lt 1) { throw "Not enough queue pairs ($Total) for the fast stage ($Fast) and $($g.Count) groups." }
    $map = [ordered]@{ fast = ((1..$Fast) -join ',') }
    $next = $Fast + 1
    foreach ($name in $g) {
        $map[$name] = (($next..($next + $each - 1)) -join ',')
        $next += $each
    }
    return $map
}

# Pure. The environment variables of one test process of a parity run, from the secrets document of the environment.
# Stage 'fast' uses databases[0] (db1), group number i (1-based) databases[i] (db2..db5). broker: the TESTS namespace
# (never serviceBus.appNamespace, the running server's own) and the queue pair set of the process. sqlserver: the two
# Service Bus variables are REMOVED ($null), so that a value in the caller's shell can never switch a polling run into
# broker mode.
function Get-ParityStageEnv {
    param([string]$Tier, [object]$Secrets, [int]$DatabaseIndex, [string]$QueuePairs = '')
    $dbs = @($Secrets.databases)
    if ($DatabaseIndex -lt 0 -or $DatabaseIndex -ge $dbs.Count -or -not $dbs[$DatabaseIndex].connectionString) { throw "The secrets file has no test database number $($DatabaseIndex + 1)." }
    $vars = [ordered]@{ MCPTASKS_SQLSERVER_CONNECTION = [string]$dbs[$DatabaseIndex].connectionString }
    if ($Tier -eq 'broker') {
        if (-not $Secrets.serviceBus -or -not $Secrets.serviceBus.namespace) { throw 'The secrets file has no Service Bus namespace (was the environment started with -WithServiceBus?).' }
        if ($QueuePairs -cnotmatch '^[0-9]+(,[0-9]+)*$') { throw "Invalid queue pair set '$QueuePairs'." }
        $vars['MCPTASKS_SERVICEBUS_NAMESPACE'] = [string]$Secrets.serviceBus.namespace
        $vars['MCPTASKS_SERVICEBUS_QUEUE_PAIRS'] = $QueuePairs
    }
    else {
        $vars['MCPTASKS_SERVICEBUS_NAMESPACE'] = $null
        $vars['MCPTASKS_SERVICEBUS_QUEUE_PAIRS'] = $null
    }
    return $vars
}

# Pure. The counts of the test summaries in a dotnet test (Microsoft Testing Platform) log: the sum of every
# "total: n", "failed: n", "succeeded: n", "skipped: n" line. $null values when the log holds no summary.
function Get-TestLogCounts {
    param([string]$Text)
    $c = [ordered]@{ Total = $null; Failed = $null; Succeeded = $null; Skipped = $null }
    foreach ($k in @('Total', 'Failed', 'Succeeded', 'Skipped')) {
        $m = [regex]::Matches([string]$Text, "(?im)^\s*$($k.ToLowerInvariant()):\s*([0-9]+)\s*$")
        if ($m.Count -gt 0) { $c[$k] = (@($m | ForEach-Object { [int]$_.Groups[1].Value }) | Measure-Object -Sum).Sum }
    }
    return [pscustomobject]$c
}

# Pure. The summary lines of a parity run. $Stages: objects { Name; Status (passed | FAILED | skipped | dry-run);
# Counts (Get-TestLogCounts or the inspector's passed/failed); Seconds; Logs }.
function Format-ParitySummary {
    param([string]$Tier, [string]$Name, [object[]]$Stages, [string]$Teardown, [string]$LogDir)
    $lines = @("== summary: setup $Tier, environment $Name, logs $LogDir")
    foreach ($s in @($Stages)) {
        $counts = ''
        if ($s.Counts) {
            $parts = @($s.Counts.PSObject.Properties | Where-Object { $null -ne $_.Value } | ForEach-Object { "$($_.Name.ToLowerInvariant()) $($_.Value)" })
            if ($parts.Count) { $counts = '  ' + ($parts -join ', ') }
        }
        $lines += ('  {0,-10} {1,-8} {2,6} s{3}' -f $s.Name, $s.Status, [int]$s.Seconds, $counts)
        foreach ($l in @($s.Logs)) { if ($l) { $lines += "             log: $l" } }
    }
    $lines += "  teardown   $Teardown"
    return $lines
}

# ---- the runtime board against the environment (CLD-060 to CLD-064) ---------------------------------------------
#
# The board (samples/McpTasks.RuntimeBoard, REF-014, REF-034 to REF-036) runs on THIS machine, bound to 127.0.0.1,
# reads the task database `app` of a hosting environment with a read-only SQL user and has no login of its own.
# Nothing is created in Azure: the SQL firewall rule for your address (Start, New-RunDatabase) is all it needs.

$script:BoardUser = 'mcptasks_board'
$script:BoardDefaultPort = 18090
$script:BoardLoginScript = 'samples/McpTasks.RuntimeBoard/sql/board-readonly-login.sql'
$script:BoardProject = 'samples/McpTasks.RuntimeBoard/McpTasks.RuntimeBoard.csproj'

# <repo>/.secrets/board-<name>/ holds the published board (bin/), its two log files and board.json (PID, port).
# The folder is gitignored with .secrets/ and removed by Stop.
function Get-EnvBoardDir {
    param([string]$Name, [string]$Root = $script:EnvRepoRoot)
    Assert-EnvName $Name
    return (Join-Path (Join-Path $Root '.secrets') "board-$Name")
}

# Pure-ish. { Running; Pid; Port; Url; HasState }. A PID counts as the board only while a `dotnet` process has it: a
# stale file (process gone, PID reused by another program) is "not running" and never makes a script kill that program.
function Get-EnvBoardStatus {
    param([string]$Name, [string]$Root = $script:EnvRepoRoot)
    $file = Join-Path (Get-EnvBoardDir -Name $Name -Root $Root) 'board.json'
    $s = [pscustomobject]@{ Running = $false; Pid = 0; Port = 0; Url = ''; HasState = $false }
    if (-not (Test-Path -LiteralPath $file)) { return $s }
    $s.HasState = $true
    try { $st = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json } catch { return $s }
    $procId = 0; $port = 0
    [void][int]::TryParse([string]$st.pid, [ref]$procId); [void][int]::TryParse([string]$st.port, [ref]$port)
    $s.Pid = $procId; $s.Port = $port; $s.Url = "http://127.0.0.1:$port"
    if ($procId -gt 0) {
        $p = Get-Process -Id $procId -ErrorAction SilentlyContinue
        if ($p -and $p.ProcessName -match '^dotnet') { $s.Running = $true }
    }
    return $s
}

# Stops the board of the environment if its PID is a running dotnet process, then removes the folder. Returns the
# sentence to print ('' when there was nothing). Never throws for a missing or stale state.
function Stop-EnvBoard {
    param([string]$Name, [string]$Root = $script:EnvRepoRoot)
    $dir = Get-EnvBoardDir -Name $Name -Root $Root
    $st = Get-EnvBoardStatus -Name $Name -Root $Root
    if (-not $st.HasState -and -not (Test-Path -LiteralPath $dir)) { return '' }
    $what = 'stale state removed (no board was running)'
    if ($st.Running) {
        Stop-Process -Id $st.Pid -Force -ErrorAction SilentlyContinue
        try { Wait-Process -Id $st.Pid -Timeout 15 -ErrorAction SilentlyContinue } catch { }
        $what = "board stopped (PID $($st.Pid), port $($st.Port)) and its files removed"
    }
    try { Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction Stop }
    catch { return "$what; WARNING: could not remove $dir ($($_.Exception.Message))" }
    return $what
}

# ---- the read-only login: the script of the board, run without sqlcmd -------------------------------------------------

# Pure. Splits a T-SQL script on lines that hold only GO (sqlcmd batch separator); empty batches are dropped.
function Split-SqlBatches([string]$Text) {
    return @([regex]::Split($Text, '(?im)^[ \t]*GO[ \t]*\r?$') | Where-Object { $_.Trim() })
}

# Pure. Replaces $(NAME) of the sqlcmd variables; throws when a variable is left or a value holds a single quote.
function Expand-SqlcmdVariables([string]$Text, [hashtable]$Values) {
    foreach ($k in $Values.Keys) {
        if ([string]$Values[$k] -match "'") { throw "The value of $k must not contain a single quote." }
        $Text = $Text.Replace('$(' + $k + ')', [string]$Values[$k])
    }
    $left = [regex]::Match($Text, '\$\([A-Za-z_][A-Za-z0-9_]*\)')
    if ($left.Success) { throw "The script uses the sqlcmd variable $($left.Value) which has no value." }
    return $Text
}

function New-BoardConnectionString([string]$Fqdn, [string]$Database, [string]$Password) {
    return "Server=$Fqdn;Database=$Database;User Id=$($script:BoardUser);Password=$Password;"
}

# Pure. Password of a connection string ('' when none); used to mask it in messages.
function Get-ConnectionStringPassword([string]$ConnectionString) {
    $m = [regex]::Match($ConnectionString, '(?i)(?:^|;)\s*(?:Password|Pwd)\s*=\s*([^;]*)')
    if ($m.Success) { return $m.Groups[1].Value.Trim() }
    return ''
}

function Get-SqlClientConnectionType {
    try { Add-Type -AssemblyName System.Data -ErrorAction Stop } catch { }
    return ('System.Data.SqlClient.SqlConnection' -as [type])
}

# Pure. A SQL error as one clear message (number, text, hint), with the secrets masked.
function Format-SqlFailure {
    param([int]$Number, [string]$Message, [string[]]$Secrets = @(), [string]$Step = '')
    $m = $Message
    foreach ($s in @($Secrets | Where-Object { $_ })) { $m = $m.Replace($s, '***') }
    $hint = switch ($Number) {
        { $_ -in 40615, 40914, 40532 } { 'The SQL firewall does not allow your current public address (or the login cannot reach this database). Open it with: az sql server firewall-rule create (see SETUP.md section 22).' }
        18456 { 'Login failed: the user or password is wrong (the secrets file may be from another environment).' }
        15151 { 'The administrator may not create users here: connect as the SQL administrator of the environment, to the task database (not master).' }
        { $_ -in 229, 230 } { 'A permission was denied.' }
        default { '' }
    }
    $where = if ($Step) { " in $Step" } else { '' }
    return "SQL error $Number$where`: $m$(if ($hint) { " $hint" })"
}

# Runs the batches with System.Data.SqlClient (Windows PowerShell 5.1 has it; no sqlcmd needed). The password is only
# in the connection string and the batch text, never on a command line or in the output.
function Invoke-SqlBatchesClient {
    param([string]$ConnectionString, [string[]]$Batches, [string[]]$Secrets = @())
    $type = Get-SqlClientConnectionType
    if (-not $type) { throw 'System.Data.SqlClient is not available in this PowerShell.' }
    $cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
    $i = 0
    try {
        $cn.Open()
        foreach ($b in $Batches) {
            $i++
            $cmd = $cn.CreateCommand(); $cmd.CommandText = $b; $cmd.CommandTimeout = 120
            [void]$cmd.ExecuteNonQuery()
        }
    }
    catch {
        $ex = $_.Exception
        while ($ex.InnerException -and $ex.GetType().Name -ne 'SqlException') { $ex = $ex.InnerException }
        if ($ex.GetType().Name -eq 'SqlException') {
            throw (Format-SqlFailure -Number $ex.Number -Message $ex.Message -Secrets $Secrets -Step $(if ($i -gt 0) { "batch $i of $(@($Batches).Count)" } else { 'connecting' }))
        }
        throw
    }
    finally { $cn.Dispose() }
}

# Runs the login script of the board as the administrator of the task database. Idempotent (the script resets the
# password). The password reaches SQL only through the connection and the batch text. Throws a message with the SQL
# error number and a hint; the password is masked.
function Install-BoardLogin {
    param([string]$AdminConnectionString, [string]$Password, [string]$ScriptPath = (Join-Path $script:EnvRepoRoot $script:BoardLoginScript))
    if ($Password -match "'") { throw 'The board password must not contain a single quote.' }
    if (-not (Test-Path -LiteralPath $ScriptPath)) { throw "The login script is missing: $ScriptPath" }
    $text = Expand-SqlcmdVariables ([IO.File]::ReadAllText($ScriptPath)) @{ BOARD_PASSWORD = $Password }
    Invoke-SqlBatchesClient -ConnectionString $AdminConnectionString -Batches (Split-SqlBatches $text) -Secrets @($Password, (Get-ConnectionStringPassword $AdminConnectionString))
}

# Proves the login: it can read a shown column, and cannot read `request` (error 230). Throws otherwise.
function Test-BoardLogin {
    param([string]$BoardConnectionString)
    $cs = if ($BoardConnectionString -match '(?i)\bEncrypt\s*=') { $BoardConnectionString } else { $BoardConnectionString.TrimEnd(';') + ';Encrypt=True;' }
    $secrets = @(Get-ConnectionStringPassword $BoardConnectionString)
    Invoke-SqlBatchesClient -ConnectionString $cs -Batches @('SELECT TOP 1 instance_id, state, labels FROM mcptasks.instances;') -Secrets $secrets
    $denied = $false
    try { Invoke-SqlBatchesClient -ConnectionString $cs -Batches @('SELECT TOP 1 request FROM mcptasks.active_tasks;') -Secrets $secrets }
    catch { if ($_.Exception.Message -match 'SQL error 230') { $denied = $true } else { throw } }
    if (-not $denied) { throw 'The board login can read the column request: the read-only grants are wrong. Nothing was started.' }
}

# The secrets file as an object (the board key is added to it). Throws when the file is missing or not hosting.
function Read-EnvSecretsForBoard([string]$Path, [string]$Name) {
    if (-not (Test-Path -LiteralPath $Path)) {
        throw "No secrets file for environment '$Name' ($Path). The environment was created on another machine, or it is dropped: the board needs the file."
    }
    $doc = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    if ([string]$doc.profile -ne 'hosting' -or -not $doc.appDatabase) {
        throw "The board needs the hosting profile (the task database 'app'); environment '$Name' has profile '$($doc.profile)'."
    }
    return $doc
}

# Makes sure the secrets file has a working `board` key and returns its connection string. A missing key: generate a
# password (never printed), create the read-only user on the task database `app`, write the key. An existing key: the
# login is checked and, when it fails, repaired with the stored password (the script is idempotent).
function Initialize-EnvBoardSecret {
    param([string]$Path, [string]$Name, [string]$ScriptPath = (Join-Path $script:EnvRepoRoot $script:BoardLoginScript))
    $doc = Read-EnvSecretsForBoard -Path $Path -Name $Name
    $admin = [string]$doc.appDatabase.connectionString
    $existing = if ($doc.PSObject.Properties['board']) { [string]$doc.board.connectionString } else { '' }
    if ($existing) {
        try { Test-BoardLogin -BoardConnectionString $existing; return $existing }
        catch { Write-Host "The stored board login does not work ($($_.Exception.Message)); creating it again." }
        $password = Get-ConnectionStringPassword $existing
    }
    else { $password = New-SqlAdminPassword }
    Install-BoardLogin -AdminConnectionString $admin -Password $password -ScriptPath $ScriptPath
    $cs = New-BoardConnectionString -Fqdn ([string]$doc.server) -Database ([string]$doc.appDatabase.name) -Password $password
    Test-BoardLogin -BoardConnectionString $cs
    $board = [ordered]@{ user = $script:BoardUser; database = [string]$doc.appDatabase.name; connectionString = $cs }
    $doc | Add-Member -NotePropertyName board -NotePropertyValue ([pscustomobject]$board) -Force
    [void](Save-EnvSecrets -Path $Path -Document $doc)
    $password = $null
    return $cs
}

# ---- starting the board ---------------------------------------------------------------------------------------------

function Test-LocalPortFree([int]$Port) {
    $l = $null
    try { $l = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $Port); $l.Start(); return $true }
    catch { return $false }
    finally { if ($l) { $l.Stop() } }
}

# What the board needs on this machine: the .NET SDK (the board is built from the repository) and a way to run SQL.
function Test-BoardPrerequisites {
    $errors = @()
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { $errors += 'The .NET SDK (dotnet) is not installed: the board is built from samples/McpTasks.RuntimeBoard.' }
    if (-not (Get-SqlClientConnectionType)) { $errors += 'System.Data.SqlClient is not available (use Windows PowerShell 5.1) to create the read-only login.' }
    return $errors
}

function Get-EnvBoardPrintable([int]$Port) { return "http://127.0.0.1:$Port" }

# Builds (dotnet publish) and starts the board as a hidden background process with the settings in ITS environment only
# (the caller's values are restored), records PID and port, waits until /api/snapshot answers with provider sqlserver
# and no error. On failure the process is stopped and the message holds the log tail. Returns the URL.
function Start-EnvBoard {
    param([string]$Name, [string]$ConnectionString, [int]$Port = $script:BoardDefaultPort, [string]$Root = $script:EnvRepoRoot, [int]$WaitSeconds = 90)
    $cur = Get-EnvBoardStatus -Name $Name -Root $Root
    if ($cur.Running) { throw "The board of '$Name' is already running ($($cur.Url), PID $($cur.Pid)). Stop it first: .\eng\azure\Show-AzureBoard.ps1 -Name $Name -Stop" }
    if (-not (Test-LocalPortFree $Port)) { throw "Port $Port on 127.0.0.1 is in use (another board? another program?). Choose another with -BoardPort." }
    $dir = Get-EnvBoardDir -Name $Name -Root $Root
    $bin = Join-Path $dir 'bin'
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    New-Item -ItemType Directory -Path $bin -Force | Out-Null
    Write-Host 'Building the board (dotnet publish, Release)...'
    $out = & dotnet publish (Join-Path $script:EnvRepoRoot $script:BoardProject) -c Release -o $bin --nologo -v q 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish of the board failed (exit $LASTEXITCODE):`n$($out.Trim())" }
    $saved = Save-EnvVars @('MCPTASKS_BOARD_PROVIDER', 'MCPTASKS_BOARD_CONNECTION', 'MCPTASKS_BOARD_PORT', 'MCPTASKS_BOARD_BIND')
    $logOut = Join-Path $dir 'board.out.log'; $logErr = Join-Path $dir 'board.err.log'
    try {
        [Environment]::SetEnvironmentVariable('MCPTASKS_BOARD_PROVIDER', 'sqlserver', 'Process')
        [Environment]::SetEnvironmentVariable('MCPTASKS_BOARD_CONNECTION', $ConnectionString, 'Process')
        [Environment]::SetEnvironmentVariable('MCPTASKS_BOARD_PORT', [string]$Port, 'Process')
        [Environment]::SetEnvironmentVariable('MCPTASKS_BOARD_BIND', '127.0.0.1', 'Process')
        $proc = Start-Process -FilePath 'dotnet' -ArgumentList @('runtime-board.dll') -WorkingDirectory $bin -WindowStyle Hidden -PassThru `
            -RedirectStandardOutput $logOut -RedirectStandardError $logErr
    }
    finally { Restore-EnvVars $saved }
    $state = [ordered]@{ pid = $proc.Id; port = $Port; started = [datetime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ') }
    [IO.File]::WriteAllText((Join-Path $dir 'board.json'), (($state | ConvertTo-Json) + "`n"), (New-Object Text.UTF8Encoding($false)))
    $url = Get-EnvBoardPrintable $Port
    $problem = ''
    $deadline = [datetime]::UtcNow.AddSeconds($WaitSeconds)
    while ([datetime]::UtcNow -lt $deadline) {
        if ($proc.HasExited) { $problem = "The board process exited (code $($proc.ExitCode))."; break }
        try {
            $snap = Invoke-RestMethod -Uri "$url/api/snapshot" -TimeoutSec 5
            if ([string]$snap.provider -eq 'sqlserver' -and -not $snap.error) { return $url }
            $problem = if ($snap.error) { "The board reports a database error: $($snap.error)" } else { "The board reports provider '$($snap.provider)', expected sqlserver." }
        }
        catch { $problem = "No answer from $url/api/snapshot yet." }
        Start-Sleep -Seconds 2
    }
    $tail = ''
    foreach ($f in $logErr, $logOut) { if (Test-Path -LiteralPath $f) { $t = (Get-Content -LiteralPath $f -Tail 8 -ErrorAction SilentlyContinue) -join "`n"; if ($t.Trim()) { $tail += "`n--- $(Split-Path $f -Leaf) ---`n$t" } } }
    $pw = Get-ConnectionStringPassword $ConnectionString
    if ($pw) { $tail = $tail.Replace($pw, '***') }
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $dir 'board.json') -Force -ErrorAction SilentlyContinue
    throw "The board did not become healthy within $WaitSeconds s. $problem Log files stay in $dir.$tail"
}

# The dry-run lines of the board steps (no secret exists yet in a dry run).
function Write-EnvBoardDryRun {
    param([string]$Name, [int]$Port)
    Write-Host "[dry-run] generate a password for the read-only user $($script:BoardUser) (never printed)"
    Write-Host "[dry-run] run $($script:BoardLoginScript) as the SQL administrator on the task database 'app' (SqlClient, no sqlcmd, the password is not on a command line); then check that the login reads mcptasks.instances and cannot read the column request"
    Write-Host "[dry-run] add the key 'board' (connection string of $($script:BoardUser)) to $(Get-EnvSecretsPath -Name $Name)"
    Write-Host "[dry-run] dotnet publish $($script:BoardProject) into $(Get-EnvBoardDir -Name $Name), start it hidden with MCPTASKS_BOARD_PROVIDER=sqlserver, MCPTASKS_BOARD_CONNECTION=<read from the secrets file>, MCPTASKS_BOARD_PORT=$Port, MCPTASKS_BOARD_BIND=127.0.0.1 in that process only; record PID and port in board.json"
    Write-Host "[dry-run] wait until $(Get-EnvBoardPrintable $Port)/api/snapshot answers with provider sqlserver and no error, then print the URL"
}
