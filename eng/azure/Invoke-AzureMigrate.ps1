# Starts the run's `migrate` Container Apps job and waits for it (stage 2; CLD-026).
#
#   powershell -File eng/azure/Invoke-AzureMigrate.ps1 -RunId <id> [-TimeoutSeconds 600] [-Attempts 2]
#
# Exit 0 only when the execution ends `Succeeded`. Requires `az login`.
# -Attempts: the job wraps the Data Protection key ring with the run's Key Vault key through a fresh managed
# identity, and an Azure RBAC role assignment can take minutes to reach the Key Vault data plane (verify), so
# one failed execution is repeated once after -RetrySeconds. A migrate is safe to repeat.

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RunId,
    [string]$JobName = 'caj-migrate',
    [int]$TimeoutSeconds = 600,
    [ValidateRange(1, 4)][int]$Attempts = 2,
    [int]$RetrySeconds = 90,
    [switch]$DryRun
)

$ErrorActionPreference = 'Continue'
. "$PSScriptRoot/AzureCommon.ps1"

$n = Get-RunNames $RunId
for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
    $execution = Invoke-Az -DryRun:$DryRun -Arguments @('containerapp', 'job', 'start', '--name', $JobName,
        '--resource-group', $n.ResourceGroup, '--query', 'name', '--output', 'tsv')
    if ($DryRun) { return }
    $execution = ($execution | Out-String).Trim()
    if (-not $execution) { throw 'The migrate job did not return an execution name.' }
    Write-Host "Started $JobName execution $execution (attempt $attempt of $Attempts)"

    $final = ''
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 10
        $status = (Invoke-Az -Arguments @('containerapp', 'job', 'execution', 'show', '--name', $JobName,
            '--resource-group', $n.ResourceGroup, '--job-execution-name', $execution,
            '--query', 'properties.status', '--output', 'tsv') | Out-String).Trim()
        Write-Host "migrate: $status"
        if ($status -eq 'Succeeded') { exit 0 }
        if ($status -in 'Failed', 'Stopped', 'Degraded') { $final = $status; break }
    }
    if (-not $final) { Write-Host '::error::migrate did not finish in time.'; exit 1 }
    if ($attempt -lt $Attempts) {
        Write-Host "migrate ended $final; trying again in $RetrySeconds s (a new role assignment can need minutes to take effect)."
        Start-Sleep -Seconds $RetrySeconds
    }
    else { Write-Host "::error::migrate ended $final"; exit 1 }
}
