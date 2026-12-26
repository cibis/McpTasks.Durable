# Shared helpers of the Azure CI scripts. Dot-source it: . "$PSScriptRoot/AzureCommon.ps1"
# Windows PowerShell 5.1 and PowerShell 7. No secret is ever written by these helpers except where a
# function says so.

$script:RunIdPattern = '^[a-z0-9][a-z0-9-]{0,23}$'

function Test-RunId([string]$RunId) {
    return ($RunId -cmatch $script:RunIdPattern)
}

function Assert-RunId([string]$RunId) {
    if (-not (Test-RunId $RunId)) {
        throw "Invalid run ID '$RunId': 1 to 24 characters of a-z, 0-9 and -, starting with a letter or digit."
    }
}

$script:KeyVaultNamePattern = '^kv-mt-[0-9a-f]{16}$'

# Key Vault names are global, 3 to 24 characters. A run ID can have 24 characters, so the vault is named from a
# hash of the run ID: 'kv-mt-' + 16 hex characters (22 characters). Teardown, the clean check and the
# sweeper recompute it, because the tags of a soft-deleted vault may not be queryable (CLD-043).
function Get-KeyVaultName([string]$RunId) {
    Assert-RunId $RunId
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes("mcptasks-vault:$RunId")) }
    finally { $sha.Dispose() }
    return 'kv-mt-' + (([BitConverter]::ToString($hash, 0, 8) -replace '-', '').ToLowerInvariant())
}

$script:RegistryNamePattern = '^crmt[0-9a-f]{16}$'

# Container registry names are global: 5 to 50 lowercase letters and digits (no hyphen). Named from a hash of the
# run ID like the vault: 'crmt' + 16 hex characters (20 characters). Only the developer environment creates one
# (CLD-056); the name is derived, so nothing has to be stored to find it again.
function Get-RegistryName([string]$RunId) {
    Assert-RunId $RunId
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes("mcptasks-registry:$RunId")) }
    finally { $sha.Dispose() }
    return 'crmt' + (([BitConverter]::ToString($hash, 0, 8) -replace '-', '').ToLowerInvariant())
}

# Service Bus namespace names are global too, and a run ID may end with a hyphen, which they do not allow: named from
# a hash of the run ID like the vault (CLD-067). 'sb-mt-' + 16 hex (22 characters, 6 to 50 allowed, starts with a
# letter, ends with a letter or digit).
function Get-RunHashSuffix([string]$RunId, [string]$Purpose) {
    Assert-RunId $RunId
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes("mcptasks-${Purpose}:$RunId")) }
    finally { $sha.Dispose() }
    return (([BitConverter]::ToString($hash, 0, 8) -replace '-', '').ToLowerInvariant())
}
function Get-ServiceBusName([string]$RunId) { return 'sb-mt-' + (Get-RunHashSuffix $RunId 'servicebus') }
# The deployed sample server's own namespace (never shared with the tests: the leader session is exclusive).
function Get-AppServiceBusName([string]$RunId) { return 'sb-mt-' + (Get-RunHashSuffix $RunId 'servicebus-app') }

# Storage account of the busy marker of the scale-to-zero profile (CLD-087): 'stmt' + 16 hex = 20 characters, lowercase
# letters and digits only (3 to 24 allowed), unique per run and deterministic from the run ID.
function Get-StorageAccountName([string]$RunId) { return 'stmt' + (Get-RunHashSuffix $RunId 'busy-storage') }

function Get-RunNames([string]$RunId) {
    Assert-RunId $RunId
    return [pscustomobject]@{
        StorageAccount = (Get-StorageAccountName $RunId)
        ResourceGroup = "rg-mcptasks-$RunId"
        SqlServer     = "sql-mcptasks-$RunId"
        Deployment    = "mcptasks-$RunId"
        KeyVault      = (Get-KeyVaultName $RunId)
        Registry      = (Get-RegistryName $RunId)
        ServiceBus    = (Get-ServiceBusName $RunId)
        AppServiceBus = (Get-AppServiceBusName $RunId)
    }
}

# ---- the subscription-level deployment record (CLD-057) -------------------------------------------------------

# Reads the run's deployment record (`mcptasks-<run id>` at subscription scope) quietly: only name, location and the
# two parameters that say whom it belongs to (never the outputs, which hold the SQL password). Returns $null when
# there is none (or it cannot be read). The record outlives the resource group and pins its location.
function Get-DeploymentRecord([string]$RunId) {
    $names = Get-RunNames $RunId
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try {
        $out = & az deployment sub show --name $names.Deployment --output json `
            --query '{name:name,location:location,runId:properties.parameters.runId.value,purpose:properties.parameters.purpose.value}' 2>$null
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $old }
    $text = (($out | Out-String)).Trim()
    if ($code -ne 0 -or -not $text) { return $null }
    try { return ($text | ConvertFrom-Json) } catch { return $null }
}

# Pure. What to do with the record found before Start creates anything and when the group does NOT exist:
# none (no record), delete (it is the record of a developer environment of this very run ID: the name was
# mcptasks-<run id>, the parameters say runId and purpose mcptasks-dev), refuse (anything else).
function Get-DeploymentRecordAction {
    param([object]$Record, [string]$RunId, [string]$Purpose = 'mcptasks-dev')
    if ($null -eq $Record) { return [pscustomobject]@{ Action = 'none'; Message = '' } }
    $name = (Get-RunNames $RunId).Deployment
    $recRun = [string]$Record.runId; $recPurpose = [string]$Record.purpose
    if ([string]$Record.name -ceq $name -and $recRun -ceq $RunId -and $recPurpose -ceq $Purpose) {
        return [pscustomobject]@{ Action = 'delete'; Message = "A leftover deployment record $name exists in location $($Record.location) (the group is gone). It pins that location, so it is deleted first." }
    }
    return [pscustomobject]@{ Action = 'refuse'; Message = "A subscription deployment named $name exists in location $($Record.location) but does not belong to a developer environment of this name (runId '$recRun', purpose '$recPurpose'). Not deleted. Look at it with ``az deployment sub show --name $name``; delete it yourself with ``az deployment sub delete --name $name`` when it is yours, or use another environment name." }
}

# Deletes the run's deployment record. A missing record is fine. Returns $true when nothing is left afterwards
# (or after -DryRun). Quiet about a missing record.
function Remove-DeploymentRecord {
    param([string]$RunId, [switch]$DryRun)
    $name = (Get-RunNames $RunId).Deployment
    $azArgs = @('deployment', 'sub', 'delete', '--name', $name)
    if ($DryRun) { Invoke-Az -DryRun -Arguments $azArgs; return $true }
    if ($null -eq (Get-DeploymentRecord $RunId)) { return $true }
    Write-Host "Deleting the subscription deployment record $name (it pins the region of the next Start)"
    Invoke-Az -AllowFailure -Arguments $azArgs | Out-Null
    return ($null -eq (Get-DeploymentRecord $RunId))
}

# Pure. `az keyvault list-deleted` output (objects with name, properties.location, properties.tags when the
# service returns them) -> the soft-deleted vaults of ONE run: the vault named from the run ID, or one whose
# tag run-id equals it (CLD-043).
function Get-RunDeletedVaults {
    param([object[]]$Deleted, [string]$RunId)
    $name = Get-KeyVaultName $RunId
    $found = @()
    foreach ($v in @($Deleted | Where-Object { $_ })) {
        $tagRun = $null
        if ($v.properties -and $v.properties.tags) { $tagRun = $v.properties.tags.'run-id' }
        if ($v.name -ceq $name -or $tagRun -ceq $RunId) { $found += $v }
    }
    return $found
}

# Pure. Every soft-deleted vault the sweeper may purge: the CI naming pattern, and, when the service returns
# tags, purpose=mcptasks-ci (a vault of someone else with a matching name is left alone).
function Get-SweepableDeletedVaults {
    param([object[]]$Deleted)
    $found = @()
    foreach ($v in @($Deleted | Where-Object { $_ })) {
        if ($v.name -cnotmatch $script:KeyVaultNamePattern) { continue }
        $purpose = $null
        if ($v.properties -and $v.properties.tags) { $purpose = $v.properties.tags.purpose }
        if ($purpose -and $purpose -cne 'mcptasks-ci' -and $purpose -cne 'mcptasks-dev') { continue }
        $found += $v
    }
    return $found
}

# Purges soft-deleted vaults (the run's vault has purge protection off on purpose, so a purge is possible).
# Returns the number of failed purges. Needs Microsoft.KeyVault/locations/deletedVaults/purge/action.
function Clear-DeletedVaults {
    param([object[]]$Vaults, [switch]$DryRun)
    $failed = 0
    foreach ($v in @($Vaults | Where-Object { $_ })) {
        $loc = if ($v.properties -and $v.properties.location) { [string]$v.properties.location } else { [string]$v.location }
        Write-Host "Purging soft-deleted vault $($v.name) ($loc)"
        $azArgs = @('keyvault', 'purge', '--name', [string]$v.name, '--location', $loc, '--output', 'none')
        if ($DryRun) { Invoke-Az -DryRun -Arguments $azArgs; continue }
        Invoke-Az -AllowFailure -Arguments $azArgs | Out-Null
        if ($LASTEXITCODE -ne 0) { $failed++ }
    }
    return $failed
}

function Get-DeletedVaults {
    # No -AllowFailure: when the list cannot be read (a missing permission), "clean" must not be reported.
    $json = Invoke-Az -Arguments @('keyvault', 'list-deleted', '--resource-type', 'vault', '--output', 'json')
    $text = ($json -join "`n").Trim()
    if (-not $text) { return @() }
    return @($text | ConvertFrom-Json)
}

# The assignment condition of the CI identity (CLD-044): roleAssignments/write only for ONE role ID and only
# for service principals (a managed identity is one); roleAssignments/delete only for assignments of that
# role. Every other action of the role is unaffected. The scope (the run's resource group) cannot be
# expressed in a condition (docs/specs/cloud.md, CLD-044).
function New-RoleAssignmentCondition([string]$RoleDefinitionId) {
    if ($RoleDefinitionId -cnotmatch '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' -and $RoleDefinitionId -cnotmatch '^<[^>]+>$') {
        throw "RoleDefinitionId must be a lower case GUID (or a <placeholder> in a dry run)."
    }
    return "((!(ActionMatches{'Microsoft.Authorization/roleAssignments/write'})) OR " +
        "(@Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {$RoleDefinitionId} AND " +
        "@Request[Microsoft.Authorization/roleAssignments:PrincipalType] ForAnyOfAnyValues:StringEqualsIgnoreCase {'ServicePrincipal'})) AND " +
        "((!(ActionMatches{'Microsoft.Authorization/roleAssignments/delete'})) OR " +
        "(@Resource[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {$RoleDefinitionId}))"
}

# 32 characters from [A-Za-z0-9], at least one upper case letter, one lower case letter and one digit.
function New-SqlAdminPassword {
    $upper = 'ABCDEFGHJKLMNPQRSTUVWXYZ'
    $lower = 'abcdefghijkmnopqrstuvwxyz'
    $digit = '23456789'
    $all = $upper + $lower + $digit
    $rng = New-Object System.Security.Cryptography.RNGCryptoServiceProvider
    function Pick([string]$set) {
        $b = New-Object byte[] 4
        do {
            $rng.GetBytes($b)
            $n = [BitConverter]::ToUInt32($b, 0)
            # reject the biased tail so every character is equally likely
            $limit = [uint32]([math]::Floor(4294967296 / $set.Length) * $set.Length - 1)
        } while ($n -gt $limit)
        return $set[[int]($n % $set.Length)]
    }
    $chars = New-Object System.Collections.Generic.List[char]
    $chars.Add((Pick $upper)); $chars.Add((Pick $lower)); $chars.Add((Pick $digit))
    while ($chars.Count -lt 32) { $chars.Add((Pick $all)) }
    # Fisher-Yates shuffle
    for ($i = $chars.Count - 1; $i -gt 0; $i--) {
        $b = New-Object byte[] 4
        $rng.GetBytes($b)
        $j = [int]([BitConverter]::ToUInt32($b, 0) % ($i + 1))
        $t = $chars[$i]; $chars[$i] = $chars[$j]; $chars[$j] = $t
    }
    $rng.Dispose()
    return (-join $chars)
}

# Tells the GitHub runner to hide a value in every later log line. Does nothing outside GitHub Actions.
function Write-Mask([string]$Value) {
    if ($env:GITHUB_ACTIONS -eq 'true' -and $Value) { Write-Host "::add-mask::$Value" }
}

# Sets an environment variable for the later steps of the same GitHub job (masked when -Secret).
function Set-JobEnv([string]$Name, [string]$Value, [switch]$Secret) {
    if ($Secret) { Write-Mask $Value }
    if ($env:GITHUB_ENV) {
        Add-Content -Path $env:GITHUB_ENV -Value "$Name=$Value" -Encoding utf8
    }
    Set-Item -Path "Env:$Name" -Value $Value
}

# Runs az. With -DryRun it only prints the command. Throws on a non-zero exit unless -AllowFailure.
function Invoke-Az {
    param([string[]]$Arguments, [switch]$DryRun, [switch]$AllowFailure)
    if ($DryRun) {
        Write-Host ('[dry-run] az ' + ($Arguments -join ' '))
        return $null
    }
    $out = & az @Arguments
    if ($LASTEXITCODE -ne 0 -and -not $AllowFailure) {
        throw "az $($Arguments[0..1] -join ' ') failed with exit code $LASTEXITCODE"
    }
    return $out
}

function Get-RunnerIp {
    # Public address of this runner. Only used by the Azure jobs, never by tests.
    return (Invoke-RestMethod -Uri 'https://api.ipify.org' -TimeoutSec 20).ToString().Trim()
}

# Reads the outputs of the run's subscription deployment (server name, admin login and password).
function Get-RunDeploymentOutputs([string]$RunId) {
    $names = Get-RunNames $RunId
    $json = Invoke-Az -Arguments @('deployment', 'sub', 'show', '--name', $names.Deployment,
        '--query', 'properties.outputs', '--output', 'json')
    return ($json -join "`n") | ConvertFrom-Json
}
