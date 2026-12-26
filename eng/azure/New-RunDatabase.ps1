# Creates the database(s) of ONE test phase on the run's SQL server (CLD-013), opens the firewall for
# this runner, and exports MCPTASKS_SQLSERVER_CONNECTION (masked) for one database.
#
#   powershell -File eng/azure/New-RunDatabase.ps1 -RunId <id> -Phase fast -Names fast -Sku S1
#   powershell -File eng/azure/New-RunDatabase.ps1 -RunId <id> -Phase g2 -Names g2 -Sku S2
#
# Never one database per test class: a phase has fixed names, 1 to 6, and its databases are deleted by
# Remove-RunDatabase.ps1 right after the phase. Requires `az login` and the run's main.bicep deployment.

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RunId,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9][a-z0-9-]{0,15}$')][string]$Phase,
    [Parameter(Mandatory)][string[]]$Names,
    [ValidateSet('S0', 'S1', 'S2')][string]$Sku = 'S1',
    [string]$Collation = 'SQL_Latin1_General_CP1_CI_AS',
    [string]$ExportDatabase = '',
    [string]$RunnerIp = '',
    [switch]$ProbeEgress,
    # Scale-to-zero profile (CLD-090): a serverless database (GP_S_Gen5_1, auto-pause after 15 minutes); -Sku is ignored.
    [switch]$Serverless,
    [switch]$DryRun
)

$ErrorActionPreference = 'Continue'
. "$PSScriptRoot/AzureCommon.ps1"

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$n = Get-RunNames $RunId
if ($Names.Count -lt 1 -or $Names.Count -gt 6) { throw 'A phase has 1 to 6 databases.' }
foreach ($name in $Names) { if ($name -cnotmatch '^[a-z0-9][a-z0-9-]{0,39}$') { throw "Invalid database name '$name'." } }
if (-not $ExportDatabase) { $ExportDatabase = $Names[0] }
if ($Names -cnotcontains $ExportDatabase) { throw "ExportDatabase '$ExportDatabase' is not in -Names." }

if ($DryRun) {
    Invoke-Az -DryRun -Arguments @('sql', 'server', 'firewall-rule', 'create', '--resource-group', $n.ResourceGroup,
        '--server', $n.SqlServer, '--name', "runner-$Phase", '--start-ip-address', '<runner ip>', '--end-ip-address', '<runner ip>')
    Invoke-Az -DryRun -Arguments @('deployment', 'group', 'create', '--resource-group', $n.ResourceGroup,
        '--name', "dbs-$RunId-$Phase", '--template-file', 'deploy/azure/modules/sql-databases.bicep', '--parameters', '@<file>')
    if ($Serverless) { Write-Host "[dry-run] serverless database (GP_S_Gen5_1, auto-pause after 15 minutes, minimum 0.5 vCore): $($Names -join ', ')" }
    if ($ProbeEgress) { & "$PSScriptRoot/Open-RunnerFirewall.ps1" -RunId $RunId -Phase $Phase -DryRun }
    return
}

$outputs = Get-RunDeploymentOutputs $RunId
$password = $outputs.sqlAdminPassword.value
$login = $outputs.sqlAdminLogin.value
$fqdn = $outputs.sqlServerFqdn.value
Write-Mask $password

if (-not $RunnerIp) { $RunnerIp = Get-RunnerIp }
Invoke-Az -Arguments @('sql', 'server', 'firewall-rule', 'create', '--resource-group', $n.ResourceGroup,
    '--server', $n.SqlServer, '--name', "runner-$Phase", '--start-ip-address', $RunnerIp,
    '--end-ip-address', $RunnerIp, '--output', 'none')

$file = Join-Path ([IO.Path]::GetTempPath()) ("mcptasks-dbs-" + [guid]::NewGuid().ToString('N') + '.json')
try {
    $doc = [ordered]@{
        '$schema'      = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'
        contentVersion = '1.0.0.0'
        parameters     = [ordered]@{
            serverName    = @{ value = $n.SqlServer }
            databaseNames = @{ value = @($Names) }
            sku           = @{ value = $Sku }
            collation     = @{ value = $Collation }
            serverless    = @{ value = [bool]$Serverless }
        }
    }
    ($doc | ConvertTo-Json -Depth 6) | Set-Content -Path $file -Encoding ascii
    Invoke-Az -Arguments @('deployment', 'group', 'create', '--resource-group', $n.ResourceGroup,
        '--name', "dbs-$RunId-$Phase", '--template-file', (Join-Path $repoRoot 'deploy/azure/modules/sql-databases.bicep'),
        '--parameters', "@$file", '--output', 'none')
}
finally {
    if (Test-Path $file) { Remove-Item -Force $file }
}

# A hosted runner can leave through several public addresses: open the others too, before anything connects (CLD-065).
if ($ProbeEgress) { & "$PSScriptRoot/Open-RunnerFirewall.ps1" -RunId $RunId -Phase $Phase }

$conn = "Server=tcp:$fqdn,1433;Initial Catalog=$ExportDatabase;User ID=$login;Password=$password;Encrypt=True;TrustServerCertificate=False;Connection Timeout=60;"
Set-JobEnv -Name 'MCPTASKS_SQLSERVER_CONNECTION' -Value $conn -Secret
Write-Host "Created $($Names -join ', ') ($Sku) for phase '$Phase'; MCPTASKS_SQLSERVER_CONNECTION points at '$ExportDatabase'."
