<# Checks that this machine can run the tests: Docker, Compose, Node, Chrome, free ports (-WithAuth: also the .NET 10 SDK and the ports of the OAuth mode).
   With -Target azure -AzureEnv <name>: instead of Docker, the Azure CLI (logged in, extension containerapp), the environment,
   its /health/ready through the ingress and its task database. Changes nothing (Azure and the database are only read). #>
[CmdletBinding()]
param([int]$Sessions = 6, [switch]$WithAuth, [ValidateSet('local', 'azure')][string]$Target = 'local', [string]$AzureEnv = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
$refusal = Test-StartParameters -Target $Target -AzureEnv $AzureEnv -WithAuth:$WithAuth
if ($refusal) { Write-Host "ERROR: $refusal" -ForegroundColor Red; exit 1 }
$problems = @()
if ($Target -eq 'azure') {
    try { $azEnv = Read-AzureEnvFile $AzureEnv; $problems += @(Get-AzurePrerequisiteProblems $azEnv) }
    catch { $problems += $_.Exception.Message }
}
$problems = @(Get-PrerequisiteProblems -Sessions $Sessions -NeedBrowser -WithAuth:$WithAuth -Azure:($Target -eq 'azure')) + $problems
if ($problems) {
    Write-Host 'Not ready:' -ForegroundColor Red
    $problems | ForEach-Object { Write-Host "  - $_" }
    exit 1
}
Write-Host 'Everything needed is in place.' -ForegroundColor Green
if (-not (Test-Path (Join-Path $script:Root 'node_modules\.setup-complete'))) {
    Write-Host 'The test tools are not installed yet; the first start installs them (or run Install-InspectorE2E.ps1).'
}
