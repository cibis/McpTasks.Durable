# One-time bootstrap of the CI identity in Azure (CLD-011).
#
#   powershell -File eng/azure/Initialize-AzureCi.ps1 -GitHubOwner <owner> -GitHubRepo <repo> `
#       -SubscriptionId <id> -Location <region> -BudgetEmails <address>          # DRY RUN: prints only
#   ... the same command plus -Apply                                              # acts, after `az login`
#
# Creates (looking up first, so a second run changes nothing): the Entra application and its service
# principal, federated credentials for the GitHub environments `azure` and `azure-teardown` (no stored
# secret; subject `repo:<owner>@<owner-id>/<repo>@<repo-id>:environment:<env>`, the ids come from
# https://api.github.com/repos/<owner>/<repo> or from -OwnerId and -RepositoryId; a credential with another
# subject is replaced), the custom role `McpTasks CI Runner` and its assignment at subscription scope WITH a condition
# (the role may write role assignments only for the built-in role "Key Vault Crypto Service Encryption User",
# only for service principals; CLD-044), the resource provider registrations, and the subscription budget.
# Prints the repository variables to set. Never assign Owner or User Access Administrator to this identity.
# Needs: a person who may create app registrations (Entra role Application Developer) and role definitions and
# assignments (Owner or User Access Administrator on the subscription), signed in with `az login`.

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GitHubOwner,
    [Parameter(Mandatory)][string]$GitHubRepo,
    [Parameter(Mandatory)][string]$SubscriptionId,
    [Parameter(Mandatory)][string]$Location,
    [Parameter(Mandatory)][string[]]$BudgetEmails,
    [string]$OwnerId,        # numeric GitHub owner id; default: read from the public GitHub API
    [string]$RepositoryId,   # numeric GitHub repository id; default: read from the public GitHub API
    [string]$AppName = 'mcptasks-ci',
    [string]$RoleName = 'McpTasks CI Runner',
    [int]$BudgetAmount = 20,
    [string]$BudgetStartDate = (Get-Date -Format 'yyyy-MM-01'),
    [switch]$Apply
)

$ErrorActionPreference = 'Continue'
. "$PSScriptRoot/AzureCommon.ps1"

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$dry = -not $Apply
if ($dry) { Write-Host 'DRY RUN: nothing is changed. Add -Apply to run the commands below.' }

if ($SubscriptionId -notmatch '^[0-9a-fA-F-]{36}$') { throw 'SubscriptionId must be a GUID.' }
if ($GitHubOwner -notmatch '^[A-Za-z0-9-]+$' -or $GitHubRepo -notmatch '^[A-Za-z0-9._-]+$') {
    throw 'GitHubOwner or GitHubRepo has characters GitHub does not allow.'
}

$scope = "/subscriptions/$SubscriptionId"
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("mcptasks-init-" + [guid]::NewGuid().ToString('N'))
if (-not $dry) { New-Item -ItemType Directory -Path $tmp | Out-Null }

try {
    Invoke-Az -DryRun:$dry -Arguments @('account', 'set', '--subscription', $SubscriptionId) | Out-Null

    # The last ones: only the developer environments, the broker tier and the scale-to-zero profile use them (CLD-056, CLD-067, CLD-087);
    # registering a provider is free and grants nothing.
    foreach ($ns in 'Microsoft.App', 'Microsoft.Sql', 'Microsoft.OperationalInsights', 'Microsoft.Consumption', 'Microsoft.KeyVault', 'Microsoft.ManagedIdentity', 'Microsoft.ContainerRegistry', 'Microsoft.ServiceBus', 'Microsoft.Insights', 'Microsoft.Storage') {
        Invoke-Az -DryRun:$dry -Arguments @('provider', 'register', '--namespace', $ns) | Out-Null
    }

    # 1. application and service principal
    $appId = Invoke-Az -DryRun:$dry -Arguments @('ad', 'app', 'list', '--display-name', $AppName,
        '--query', '[0].appId', '--output', 'tsv')
    if ($dry) { $appId = '<app-id>' }
    elseif (-not $appId) {
        $appId = Invoke-Az -Arguments @('ad', 'app', 'create', '--display-name', $AppName,
            '--query', 'appId', '--output', 'tsv')
    }
    else { Write-Host "Application '$AppName' exists." }
    if ($dry) {
        Write-Host "[dry-run] (creates the application '$AppName' unless it exists)"
        Write-Host '[dry-run] az ad app create --display-name' $AppName '--query appId --output tsv'
    }

    $sp = Invoke-Az -DryRun:$dry -Arguments @('ad', 'sp', 'list', '--filter', "appId eq '$appId'",
        '--query', '[0].id', '--output', 'tsv')
    if ($dry) { Write-Host "[dry-run] az ad sp create --id $appId   (unless it exists)" }
    elseif (-not $sp) { Invoke-Az -Arguments @('ad', 'sp', 'create', '--id', $appId) | Out-Null }

    # 2. federated credentials: one per GitHub environment. GitHub presents the immutable subject
    # repo:<owner>@<owner-id>/<repo>@<repo-id>:environment:<env>; the plain repo:<owner>/<repo> form never matches.
    $ownerPart = $GitHubOwner; $repoPart = $GitHubRepo
    if (-not $OwnerId -or -not $RepositoryId) {
        try {
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
            $info = Invoke-RestMethod -Uri "https://api.github.com/repos/$GitHubOwner/$GitHubRepo" -TimeoutSec 30 `
                -Headers @{ 'User-Agent' = 'mcptasks-initialize-azureci'; Accept = 'application/vnd.github+json' }
        }
        catch { throw "Cannot read the numeric ids of $GitHubOwner/$GitHubRepo from the GitHub API ($($_.Exception.Message)). Pass -OwnerId and -RepositoryId (repository settings, or https://api.github.com/repos/<owner>/<repo>: fields owner.id and id)." }
        if (-not $OwnerId) { $OwnerId = [string]$info.owner.id; $ownerPart = $info.owner.login }
        if (-not $RepositoryId) { $RepositoryId = [string]$info.id; $repoPart = $info.name }
    }
    if ($OwnerId -notmatch '^[0-9]+$' -or $RepositoryId -notmatch '^[0-9]+$') { throw 'OwnerId and RepositoryId must be numbers.' }
    foreach ($environment in 'azure', 'azure-teardown') {
        $credName = "github-$environment"
        $subject = "repo:$ownerPart@$OwnerId/$repoPart@${RepositoryId}:environment:$environment"
        $body = @{
            name      = $credName
            issuer    = 'https://token.actions.githubusercontent.com'
            subject   = $subject
            audiences = @('api://AzureADTokenExchange')
        } | ConvertTo-Json -Compress
        $file = Join-Path $tmp "$credName.json"
        $current = Invoke-Az -DryRun:$dry -AllowFailure -Arguments @('ad', 'app', 'federated-credential', 'list',
            '--id', $appId, '--query', "[?name=='$credName'].subject | [0]", '--output', 'tsv')
        if ($dry) {
            Write-Host "[dry-run] credential file $credName.json = $body"
            Write-Host "[dry-run] az ad app federated-credential delete --id $appId --federated-credential-id $credName  (only if it exists with another subject)"
            Write-Host "[dry-run] az ad app federated-credential create --id $appId --parameters <file>  (unless it exists with this subject)"
        }
        elseif ("$current".Trim() -eq $subject) { Write-Host "Federated credential '$credName' exists." }
        else {
            if ("$current".Trim()) {
                Write-Host "Replacing federated credential '$credName': its subject '$("$current".Trim())' differs from '$subject'."
                Invoke-Az -Arguments @('ad', 'app', 'federated-credential', 'delete', '--id', $appId,
                    '--federated-credential-id', $credName) | Out-Null
            }
            Set-Content -Path $file -Value $body -Encoding ascii
            Invoke-Az -Arguments @('ad', 'app', 'federated-credential', 'create', '--id', $appId,
                '--parameters', $file) | Out-Null
        }
    }

    # 3. custom role (narrowest actions, marked verify in the file) and its assignment.
    # The role holds roleAssignments/write and /delete (a run gives its managed identity access to its Key Vault
    # key). That is only safe WITH a condition: one built-in role, service principals only (CLD-044). The
    # assignment is therefore never created without the condition, and an existing one without or with another
    # condition is removed BEFORE the role definition is updated (so the broader role is never live unconditioned).
    $delegatedRoleName = 'Key Vault Crypto Service Encryption User'
    if ($dry) {
        # In a dry run nothing is read from Azure: the ID of the built-in role is looked up at -Apply time.
        $delegatedRoleId = '<id-of-the-built-in-role>'
        Write-Host "[dry-run] az role definition list --name '$delegatedRoleName' --query [0].name --output tsv"
    }
    else {
        $delegatedRoleId = (Invoke-Az -Arguments @('role', 'definition', 'list', '--name', $delegatedRoleName,
            '--query', '[0].name', '--output', 'tsv') | Out-String).Trim()
        if (-not $delegatedRoleId) { throw "Built-in role '$delegatedRoleName' not found." }
    }
    $condition = New-RoleAssignmentCondition $delegatedRoleId
    Write-Host "Role assignment condition (the CI identity may write role assignments only for the built-in role '$delegatedRoleName', only for service principals, and delete only those):"
    Write-Host "  $condition"
    $roleTemplate = Get-Content (Join-Path $repoRoot 'deploy/azure/foundation/role-definition.json') -Raw
    $roleJson = $roleTemplate.Replace('/subscriptions/<subscription-id>', $scope)
    $roleFile = Join-Path $tmp 'role.json'
    $roleExists = Invoke-Az -DryRun:$dry -Arguments @('role', 'definition', 'list', '--name', $RoleName,
        '--scope', $scope, '--query', '[0].name', '--output', 'tsv')
    # `az role assignment list --role <name>` fails when the role does not exist, so the role is created FIRST when it
    # is missing (then no assignment can exist). When it exists, an assignment lacking the condition is removed
    # BEFORE the definition is updated.
    if ($dry) {
        Write-Host '[dry-run] az role definition create --role-definition <role.json from deploy/azure/foundation/role-definition.json>  (only if it does not exist yet)'
        Write-Host "[dry-run] az role assignment list --assignee $appId --role '$RoleName' --scope $scope  (only if the role exists; an assignment without the required condition is deleted)"
        Write-Host '[dry-run] az role definition update --role-definition <role.json>  (if it exists)'
    }
    else {
        Set-Content -Path $roleFile -Value $roleJson -Encoding ascii
        if (-not $roleExists) {
            Invoke-Az -Arguments @('role', 'definition', 'create', '--role-definition', $roleFile) | Out-Null
        }
        else {
            $existing = Invoke-Az -Arguments @('role', 'assignment', 'list', '--assignee', $appId,
                '--role', $RoleName, '--scope', $scope, '--query', '[0].{id:id,condition:condition}', '--output', 'json')
            if ($existing) {
                $ex = ($existing -join "`n") | ConvertFrom-Json
                if ($ex -and $ex.id -and $ex.condition -ne $condition) {
                    Write-Host 'Removing the existing assignment without the required condition; it is recreated below.'
                    Invoke-Az -Arguments @('role', 'assignment', 'delete', '--ids', $ex.id) | Out-Null
                }
            }
            Invoke-Az -Arguments @('role', 'definition', 'update', '--role-definition', $roleFile) | Out-Null
        }
    }
    $assigned = Invoke-Az -DryRun:$dry -Arguments @('role', 'assignment', 'list', '--assignee', $appId,
        '--role', $RoleName, '--scope', $scope, '--query', '[0].id', '--output', 'tsv')
    if ($dry) {
        Write-Host "[dry-run] az role assignment create --assignee $appId --role '$RoleName' --scope $scope --condition <the condition above> --condition-version 2.0  (unless it exists)"
    }
    elseif (-not $assigned) {
        # A role definition created seconds earlier may not be assignable yet: retry only for that error, at most 6 attempts, 15 s apart.
        $maxAttempts = 6
        for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
            $result = & az role assignment create --assignee $appId --role $RoleName --scope $scope --condition $condition --condition-version 2.0 2>&1 | Out-String
            if ($LASTEXITCODE -eq 0) { break }
            if ($attempt -lt $maxAttempts -and $result -match 'RoleDefinitionDoesNotExist|role definition.{0,80}(does not exist|not found)|Cannot find role') {
                Write-Host "The new role is not assignable yet (attempt $attempt of $maxAttempts); waiting 15 s."
                Start-Sleep -Seconds 15
            }
            else { throw "az role assignment create failed with exit code ${LASTEXITCODE}: $result" }
        }
    }

    # 4. budget
    $paramFile = Join-Path $tmp 'budget.parameters.json'
    $budgetParams = @{
        '$schema'      = 'https://schema.management.azure.com/schemas/2018-05-01/subscriptionDeploymentParameters.json#'
        contentVersion = '1.0.0.0'
        parameters     = @{
            amount        = @{ value = $BudgetAmount }
            startDate     = @{ value = $BudgetStartDate }
            contactEmails = @{ value = @($BudgetEmails) }
        }
    } | ConvertTo-Json -Depth 6
    if ($dry) { Write-Host '[dry-run] budget parameters = (your amount, start date and recipients)' }
    else { Set-Content -Path $paramFile -Value $budgetParams -Encoding ascii }
    Invoke-Az -DryRun:$dry -Arguments @('deployment', 'sub', 'create', '--name', 'mcptasks-budget',
        '--location', $Location, '--template-file', (Join-Path $repoRoot 'deploy/azure/foundation/budget.bicep'),
        '--parameters', "@$paramFile") | Out-Null

    # 5. what to configure in GitHub
    $tenant = '<tenant-id>'
    if (-not $dry) { $tenant = (Invoke-Az -Arguments @('account', 'show', '--query', 'tenantId', '--output', 'tsv')) }
    Write-Host ''
    Write-Host 'Set these repository VARIABLES (not secrets) in GitHub:'
    Write-Host "  AZURE_CLIENT_ID       = $appId"
    Write-Host "  AZURE_TENANT_ID       = $tenant"
    Write-Host "  AZURE_SUBSCRIPTION_ID = $SubscriptionId"
    Write-Host "  AZURE_LOCATION        = $Location"
    if ($dry) { Write-Host 'DRY RUN finished. Nothing was changed.' }
}
finally {
    if (-not $dry -and (Test-Path $tmp)) { Remove-Item -Recurse -Force $tmp }
}
