# Azure fast tier (CLD-019). Mirrors eng/test-fast.ps1 without its PostgreSQL step.
#
#   $env:MCPTASKS_SQLSERVER_CONNECTION = '<ADO.NET string of one empty Azure SQL database, admin rights>'
#   powershell -File eng/test-azure-fast.ps1
#
# Runs the core unit tests and the SQL Server conformance suite against that database. With the variable
# set the conformance fixture starts no container and never creates or drops a database.

$ErrorActionPreference = 'Continue'
Set-Location (Split-Path $PSScriptRoot -Parent)

if (-not $env:MCPTASKS_SQLSERVER_CONNECTION) {
    Write-Host 'MCPTASKS_SQLSERVER_CONNECTION is not set.'
    Write-Host 'Set it to the ADO.NET connection string of ONE existing empty Azure SQL database (admin rights);'
    Write-Host 'without it the conformance suite would start a local container and test nothing in Azure.'
    Write-Host 'See deploy/azure/SETUP.md. For the local fast run use eng/test-fast.ps1.'
    exit 2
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

$results | Format-Table -AutoSize | Out-Host
Write-Host ("Total: {0} s" -f [int]$total.Elapsed.TotalSeconds)

if ($results | Where-Object { $_.Exit -ne 0 }) { exit 1 }
exit 0
