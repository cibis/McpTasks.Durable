# Waits until the deployed sample server answers /health/ready with 200, and exports the variables the
# system tests need (CLD-025): MCPTASKS_SYSTEM_TARGET=azure, MCPTASKS_AZURE_RESOURCE_GROUP,
# MCPTASKS_AZURE_APP_NAME and MCPTASKS_AZURE_BASE_URL.
#
#   powershell -File eng/azure/Wait-AzureApp.ps1 -RunId <id> [-TimeoutSeconds 300]
#
# The calling machine must be inside the app's IP restriction. Requires `az login`.

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RunId,
    [int]$TimeoutSeconds = 300
)

$ErrorActionPreference = 'Continue'
. "$PSScriptRoot/AzureCommon.ps1"

$n = Get-RunNames $RunId
$o = Get-RunDeploymentOutputs $RunId
$base = [string]$o.appBaseUrl.value
$app = [string]$o.appName.value
if (-not $base) { throw 'The deployment has no sample server (deployHosting and deployApp must be true).' }

Set-JobEnv -Name 'MCPTASKS_SYSTEM_TARGET' -Value 'azure'
Set-JobEnv -Name 'MCPTASKS_AZURE_RESOURCE_GROUP' -Value $n.ResourceGroup
Set-JobEnv -Name 'MCPTASKS_AZURE_APP_NAME' -Value $app
Set-JobEnv -Name 'MCPTASKS_AZURE_BASE_URL' -Value $base

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ((Get-Date) -lt $deadline) {
    try {
        $r = Invoke-WebRequest -Uri "$base/health/ready" -UseBasicParsing -TimeoutSec 15
        if ($r.StatusCode -eq 200) { Write-Host "Ready: $base"; exit 0 }
    }
    catch { Write-Host "not ready yet: $($_.Exception.Message)" }
    Start-Sleep -Seconds 10
}
Write-Host "::error::$base/health/ready did not return 200 in time."
exit 1
