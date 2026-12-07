<# Shows the running test environment: instances, sessions, URLs, and the commands for logs. #>
[CmdletBinding()] param()
. (Join-Path $PSScriptRoot 'lib.ps1')
$state = Read-State
if (-not $state) { Write-Host 'No environment is recorded.'; exit 0 }
Write-Host "Mode: $($state.mode), started $($state.startedAt)"
if ($state.target -eq 'azure') {
    $a = $state.azure
    Write-Host "Target: azure environment $($a.env)  server $($a.baseUrl)/mcp"
    $state.instances | ForEach-Object { Write-Host ("  replica {0}  (at start; the live list: az containerapp replica list -g {1} -n {2} --query [].name -o tsv)" -f $_.name, $a.resourceGroup, $a.app) }
    $state.sessions | ForEach-Object { Write-Host ("  session {0} owner {1,-9} {2}" -f $_.n, $_.owner, $_.url) }
    Write-Host ''
    Write-Host 'Logs (read-only):'
    Write-Host "  az containerapp logs show -g $($a.resourceGroup) -n $($a.app) --type console --tail 300 --format text --follow false --revision <revision> --replica <replica>"
    Write-Host 'Tasks, from the task database (read-only):'
    Write-Host "  powershell -File eng\inspector-e2e\task-db.ps1 -Action recent -AsTable -SecretsFile .secrets\azure-env-$($a.env).json"
    exit 0
}
$state.instances | ForEach-Object { Write-Host ("  instance {0,-12} http://127.0.0.1:{1}/mcp" -f $_.name, $_.port) }
$state.sessions | ForEach-Object { Write-Host ("  session {0} owner {1,-9} instance {2,-12} {3}" -f $_.n, $_.owner, $_.assigned, $_.url) }
if ($state.auth) { Write-AuthBlock $state.auth }
if ($state.board) { Write-Host "  runtime board   $($state.board)" }
Write-Host ''
Write-Host 'Logs of the instances:'
Write-Host "  docker compose -f deploy/compose/compose.yaml --profile postgres -p $($script:Project) logs --no-log-prefix app1 app2 app-extra"
if ($state.auth) {
    Write-Host 'Logs of the OAuth parts: .state\auth-sample.log(.err), .state\auth-inspector-<user>.log(.err); Keycloak: docker compose -f deploy/compose/compose.yaml --profile auth -p mcptasks-insp logs keycloak'
}
