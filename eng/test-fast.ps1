# Fast test subset (about 9 minutes). Needs Docker.
#
#   powershell -File eng/test-fast.ps1
#
# Runs the core unit tests, every PostgreSQL provider test (conformance included) and the SQL Server
# conformance suite, the unit tests of the system-test harness (no scenario runs) and the authenticated
# sample tests with a local issuer. It does not run the SQL Server provider tests, the system scenarios, the
# Keycloak tests or the slow key-removal test: those belong to the full run.

$ErrorActionPreference = 'Continue'
Set-Location (Split-Path $PSScriptRoot -Parent)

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
Invoke-Step 'sample server unit tests (database wait; no Docker)' @(
    'test', '--project', 'tests/McpTasks.Sample.Server.Tests', '--no-build')
Invoke-Step 'PostgreSQL provider and conformance tests' @(
    'test', '--project', 'tests/McpTasks.Durable.PostgreSql.Tests', '--no-build')
Invoke-Step 'system-test harness unit tests (no Docker, no Azure)' @(
    'test', '--project', 'tests/McpTasks.SystemTests', '--no-build', '--filter-trait', 'Category=Unit')
# The authenticated sample with real signed tokens from a local issuer (about 90 tests, needs Docker for a
# PostgreSQL container). The tests against a real Keycloak (trait Realm=Keycloak: image pull, about 2 more
# minutes) and the 8 minute key-removal test (trait Slow=true) belong to the full run only.
Invoke-Step 'authenticated sample tests (local issuer; no Keycloak, no slow test)' @(
    'test', '--project', 'tests/McpTasks.AuthenticatedSample.Tests', '--no-build',
    '--filter-not-trait', 'Realm=Keycloak', '--filter-not-trait', 'Slow=true')
Invoke-Step 'SQL Server conformance suite' @(
    'test', '--project', 'tests/McpTasks.Durable.SqlServer.Tests', '--no-build',
    '--filter-namespace', 'McpTasks.Durable.SqlServer.Tests.Conformance')

$results | Format-Table -AutoSize | Out-Host
Write-Host ("Total: {0} s" -f [int]$total.Elapsed.TotalSeconds)

if ($results | Where-Object { $_.Exit -ne 0 }) { exit 1 }
exit 0
