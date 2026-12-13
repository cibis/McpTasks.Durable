# Generates a tiny consumer project that references the published library packages by exact version
# (CLD-033). With -Build it restores and builds it (the restore reads nuget.org, or -Source). With -DryRun it
# writes nothing and reads nothing. It never publishes anything.
#
#   powershell -File eng/release/New-ConsumerSmoke.ps1 -OutputDir <empty temp dir> -Version 1.0.0-preview.2 [-Source <feed>] [-Build]
#   powershell -File eng/release/New-ConsumerSmoke.ps1 -OutputDir <dir> -Version 1.0.0-preview.2 -DryRun

[CmdletBinding()]
param(
    [string]$OutputDir = '',
    [string]$Version = '',
    [string]$Source = 'https://api.nuget.org/v3/index.json',
    [string[]]$PackageIds = @(),
    [switch]$Build,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/ReleaseCommon.ps1"

# Pure. The three files of the project as a hashtable name -> text.
function New-ConsumerSmokeFiles([string]$Version, [string]$Source, [string[]]$PackageIds) {
    $refs = ($PackageIds | ForEach-Object { '    <PackageReference Include="{0}" Version="[{1}]" />' -f $_, $Version }) -join "`n"
    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
$refs
  </ItemGroup>
</Project>
"@
    # Only names that must exist in the public API are used, so the build proves the packages are usable.
    # Nothing connects: the Service Bus names are only compiled (nameof, typeof), never called.
    $program = @'
using McpTasks.Durable.AzureServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.PostgreSql;
using McpTasks.Durable.SqlServer;

Console.WriteLine(typeof(DurableTasksOptions).Assembly.GetName().Version);
Console.WriteLine(nameof(PostgreSqlDurableTasksOptionsExtensions.UsePostgreSql));
Console.WriteLine(nameof(SqlServerDurableTasksOptionsExtensions.UseSqlServer));
Console.WriteLine(nameof(AzureServiceBusServiceCollectionExtensions.AddMcpTasksAzureServiceBus));
Console.WriteLine(new AzureServiceBusBrokerOptions().WorkQueueName);
'@
    $config = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="release-source" value="$Source" />
  </packageSources>
</configuration>
"@
    return @{ 'Consumer.csproj' = $csproj; 'Program.cs' = $program; 'NuGet.config' = $config }
}

if ($MyInvocation.InvocationName -ne '.') {
    if (-not $Version) { throw 'Give -Version.' }
    if (-not $OutputDir) { throw 'Give -OutputDir.' }
    if (@($PackageIds).Count -eq 0) { $PackageIds = @($script:SymbolPackageIds) }   # the five libraries; the template is installed, not referenced
    $files = New-ConsumerSmokeFiles -Version $Version -Source $Source -PackageIds $PackageIds
    if ($DryRun) {
        Write-Host "[dry-run] would write $($files.Keys -join ', ') to $OutputDir for version $Version and packages $($PackageIds -join ', ')"
        if ($Build) { Write-Host '[dry-run] would run: dotnet build (restore from the source above)' }
        exit 0
    }
    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    foreach ($name in $files.Keys) { [IO.File]::WriteAllText((Join-Path $OutputDir $name), $files[$name]) }
    Write-Host "Wrote the consumer project to $OutputDir"
    if ($Build) {
        Push-Location $OutputDir
        try {
            & dotnet build -c Release --nologo
            if ($LASTEXITCODE -ne 0) { throw "The consumer project did not build (exit $LASTEXITCODE)." }
        }
        finally { Pop-Location }
    }
    exit 0
}
