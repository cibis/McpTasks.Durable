# Azure fast tier (CLD-019) and the test steps of the broker tier (CLD-070).
#
#   $env:MCPTASKS_SQLSERVER_CONNECTION = '<ADO.NET string of one empty Azure SQL database, admin rights>'
#   powershell -File eng/test-azure-fast.ps1                  # -Tier sqlserver (default)
#
#   $env:MCPTASKS_SQLSERVER_CONNECTION = '<as above>'
#   $env:MCPTASKS_SERVICEBUS_NAMESPACE = '<namespace>.servicebus.windows.net'         # not a secret
#   powershell -File eng/test-azure-fast.ps1 -Tier broker
#
# sqlserver: the core unit tests and the SQL Server conformance suite against that database (mirrors eng/test-fast.ps1
# without its PostgreSQL step). With the variable set the conformance fixture starts no container and never creates or
# drops a database.
# broker: the sqlserver steps (fast subset against Azure SQL) with the Service Bus namespace set, then the SQL Server
# provider tests tagged Broker=Real (two instances through the real Service Bus) on the same database, then
# tests/McpTasks.Durable.AzureServiceBus.Tests (Category=Azure; queues work and signals), then
# tests/McpTasks.AuthenticatedSample.Tests (--filter-trait Broker=Real: two instances of the authenticated sample, own
# process, the same database, one queue pair of this process's MCPTASKS_SERVICEBUS_QUEUE_PAIRS set; CLD-076). Service Bus
# is reached with the caller's `az login` (no key, no connection string: local auth is off).
# The steps run one after the other, never at the same time: the Service Bus tests need exclusive use of the
# namespace's `leader` session. Never point MCPTASKS_SERVICEBUS_NAMESPACE at the namespace of a running server (a
# hosting environment gives its server a namespace of its own). This script deploys nothing: eng/azure/Invoke-AzureTier.ps1
# creates the resources, runs it and tears everything down; or use your own environment (SETUP.md section 23).

[CmdletBinding()]
param([ValidateSet('sqlserver', 'broker')][string]$Tier = 'sqlserver')

$ErrorActionPreference = 'Continue'
Set-Location (Split-Path $PSScriptRoot -Parent)

if (-not $env:MCPTASKS_SQLSERVER_CONNECTION) {
    Write-Host 'MCPTASKS_SQLSERVER_CONNECTION is not set.'
    Write-Host 'Set it to the ADO.NET connection string of ONE existing empty Azure SQL database (admin rights);'
    Write-Host 'without it the conformance suite would start a local container and test nothing in Azure.'
    Write-Host 'See deploy/azure/SETUP.md. For the local fast run use eng/test-fast.ps1.'
    exit 2
}
if ($Tier -eq 'broker' -and -not $env:MCPTASKS_SERVICEBUS_NAMESPACE) {
    Write-Host 'MCPTASKS_SERVICEBUS_NAMESPACE is not set: the fully qualified namespace (<name>.servicebus.windows.net) with'
    Write-Host 'the queues of modules/service-bus.bicep and the data roles for your az login. There is no local Service Bus run.'
    Write-Host 'Never the namespace of a running server. See deploy/azure/SETUP.md section 23 (eng/azure/Invoke-AzureTier.ps1 -Tier'
    Write-Host "$Tier does everything)."
    exit 2
}
$project = @{ broker = 'tests/McpTasks.Durable.AzureServiceBus.Tests' }[$Tier]
if ($project -and -not (Test-Path -LiteralPath $project)) {
    Write-Host "$project does not exist yet (it is written by the tests module). Nothing to run."
    exit 2
}
$authProject = 'tests/McpTasks.AuthenticatedSample.Tests'
if ($Tier -eq 'broker' -and -not (Test-Path -LiteralPath $authProject)) {
    Write-Host "$authProject does not exist. Nothing to run."
    exit 2
}

# Pure. The single queue pair number of the authenticated sample step (CLD-076): the first number of the pair set of
# this process (the parity runner gives the fast stage 1,2,3,4), or $null when no set is given (the tests then use the
# pair work/signals). The steps run one after the other, so the pair is free when the step starts.
function Get-AuthSamplePair([string]$PairSet) {
    if ($PairSet -cmatch '^([0-9]+)(,[0-9]+)*$') { return $Matches[1] }
    return $null
}

$total = [Diagnostics.Stopwatch]::StartNew()
$results = @()

function Invoke-Step([string]$name, [string[]]$arguments) {
    Write-Host "== $name"
    $watch = [Diagnostics.Stopwatch]::StartNew()
    & dotnet @arguments | Out-Host
    $script:results += [pscustomobject]@{
        Step    = $name
        Exit    = $LASTEXITCODE
        Seconds = [int]$watch.Elapsed.TotalSeconds
    }
}

Invoke-Step 'build' @('build')
if ($results[0].Exit -ne 0) { exit $results[0].Exit }

Invoke-Step 'core unit tests' @(
    'test', '--project', 'tests/McpTasks.Durable.Tests', '--no-build')
Invoke-Step 'SQL Server conformance suite (Azure SQL Database)' @(
    'test', '--project', 'tests/McpTasks.Durable.SqlServer.Tests', '--no-build',
    '--filter-namespace', 'McpTasks.Durable.SqlServer.Tests.Conformance')
if ($Tier -eq 'broker') {
    Invoke-Step 'SQL Server broker tests against the real Service Bus (Broker=Real)' @(
        'test', '--project', 'tests/McpTasks.Durable.SqlServer.Tests', '--no-build',
        '--filter-trait', 'Broker=Real', '--filter-not-trait', 'Server=Own')
    Invoke-Step 'Service Bus broker tests (Azure Service Bus)' @(
        'test', '--project', $project, '--no-build', '--filter-trait', 'Category=Azure')
    # CLD-076: its own process on the same database (db1; the project resets it itself) and ONE pair of this process's set.
    $savedPairs = $env:MCPTASKS_SERVICEBUS_QUEUE_PAIRS
    $env:MCPTASKS_SERVICEBUS_QUEUE_PAIRS = Get-AuthSamplePair $savedPairs
    try {
        Invoke-Step 'Authenticated sample broker tests (real Service Bus and Azure SQL)' @(
            'test', '--project', $authProject, '--no-build', '--filter-trait', 'Broker=Real')
    }
    finally { $env:MCPTASKS_SERVICEBUS_QUEUE_PAIRS = $savedPairs }
}

$results | Format-Table -AutoSize | Out-Host
Write-Host ("Total: {0} s" -f [int]$total.Elapsed.TotalSeconds)

if ($results | Where-Object { $_.Exit -ne 0 }) { exit 1 }
exit 0
