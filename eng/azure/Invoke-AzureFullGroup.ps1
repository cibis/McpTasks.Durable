# Runs ONE group of the SQL Server provider tests against the Azure SQL database named by
# MCPTASKS_SQLSERVER_CONNECTION (CLD-019). Groups come from
# tests/McpTasks.Durable.SqlServer.Tests/azure-groups.json (see New-GroupMatrix.ps1).
#
#   powershell -File eng/azure/Invoke-AzureFullGroup.ps1 -GroupName g1 [-NoBuild] [-PrintOnly]
#
# Tests that carry [Trait("Server","Own")] need their own server and are excluded.

[CmdletBinding()]
param(
    [string]$GroupName,
    [string]$GroupsFile = 'tests/McpTasks.Durable.SqlServer.Tests/azure-groups.json',
    [switch]$NoBuild,
    [switch]$PrintOnly
)

$ErrorActionPreference = 'Continue'

# Pure: the dotnet arguments for a list of classes.
function Get-FullGroupArguments {
    param([string[]]$Classes, [bool]$NoBuild = $true)
    $a = @('test', '--project', 'tests/McpTasks.Durable.SqlServer.Tests')
    if ($NoBuild) { $a += '--no-build' }
    foreach ($c in $Classes) { $a += @('--filter-class', $c) }
    $a += @('--filter-not-trait', 'Server=Own')
    return $a
}

if ($MyInvocation.InvocationName -ne '.') {
    Set-Location (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent)
    if (-not $GroupName) { throw '-GroupName is required.' }
    $doc = Get-Content $GroupsFile -Raw | ConvertFrom-Json
    $group = @($doc.groups | Where-Object { $_.name -ceq $GroupName })
    if ($group.Count -ne 1) { throw "Group '$GroupName' not found in $GroupsFile." }
    $classes = @($group[0].classes | Where-Object { $_ })
    if ($classes.Count -eq 0) { throw "Group '$GroupName' is empty." }
    $arguments = Get-FullGroupArguments -Classes $classes -NoBuild $true   # built just below unless -NoBuild was given
    if ($PrintOnly) { Write-Host ('dotnet ' + ($arguments -join ' ')); exit 0 }
    if (-not $env:MCPTASKS_SQLSERVER_CONNECTION) {
        Write-Host 'MCPTASKS_SQLSERVER_CONNECTION is not set. It must hold the ADO.NET connection string of one empty Azure SQL database (see deploy/azure/SETUP.md).'
        exit 2
    }
    if (-not $NoBuild) { & dotnet build; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE } }
    & dotnet @arguments
    exit $LASTEXITCODE
}
