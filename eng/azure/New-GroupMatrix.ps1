# Reads the test groups and writes the GitHub Actions matrix (CLD-018).
#
#   powershell -File eng/azure/New-GroupMatrix.ps1 [-GroupsFile <path>] [-OutputName matrix]
#
# Input (written by the tests module): {"groups":[{"name":"g1","classes":["A.B.C"]}],"ownServer":["A.B.D"]}
# Output: {"include":[{"name":"g1","classes":1}]}. In GitHub Actions it is also written as the step output
# `matrix`. Fails on an empty group, a duplicate class, a class both in a group and in ownServer, a
# missing file, or more than 4 groups (one database per group; 1 fast + 4 groups + 1 system = the cap of 6 databases per run).

[CmdletBinding()]
param(
    [string]$GroupsFile = '',
    [string]$OutputName = 'matrix',
    [int]$MaxGroups = 4
)

$ErrorActionPreference = 'Stop'
if (-not $GroupsFile) {
    $GroupsFile = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'tests/McpTasks.Durable.SqlServer.Tests/azure-groups.json'
}

# Pure: returns the matrix JSON text or throws.
function New-GroupMatrix {
    param([object]$Doc, [int]$MaxGroups = 4)
    $groups = @($Doc.groups | Where-Object { $_ })
    if ($groups.Count -eq 0) { throw 'azure-groups.json has no groups.' }
    if ($groups.Count -gt $MaxGroups) { throw "$($groups.Count) groups: at most $MaxGroups are allowed (one billed database per group)." }
    $seen = @{}
    foreach ($o in @($Doc.ownServer | Where-Object { $_ })) { $seen[[string]$o] = 'ownServer' }
    $include = @()
    $groupNames = @{}
    foreach ($g in $groups) {
        $name = [string]$g.name
        if ($name -cnotmatch '^[a-z0-9][a-z0-9-]{0,39}$') { throw "Invalid group name '$name' (a-z, 0-9, -, max 40)." }
        if ($groupNames.ContainsKey($name)) { throw "Duplicate group name '$name'." }
        $groupNames[$name] = $true
        $classes = @($g.classes | Where-Object { $_ })
        if ($classes.Count -eq 0) { throw "Group '$name' is empty." }
        foreach ($c in $classes) {
            $key = [string]$c
            if ($seen.ContainsKey($key)) { throw "Class '$key' is listed twice (in '$name' and in '$($seen[$key])')." }
            $seen[$key] = $name
        }
        $include += [ordered]@{ name = $name; classes = $classes.Count }
    }
    return (@{ include = $include } | ConvertTo-Json -Compress -Depth 5)
}

if ($MyInvocation.InvocationName -ne '.') {
    if (-not (Test-Path $GroupsFile)) { throw "Groups file not found: $GroupsFile" }
    $doc = Get-Content $GroupsFile -Raw | ConvertFrom-Json
    $json = New-GroupMatrix -Doc $doc -MaxGroups $MaxGroups
    Write-Host $json
    if ($env:GITHUB_OUTPUT) { Add-Content -Path $env:GITHUB_OUTPUT -Value "$OutputName=$json" -Encoding utf8 }
}
