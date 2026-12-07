<#
.SYNOPSIS
  Key rotation in the test Keycloak (started with -WithAuth): adds a new RSA signing key to realm mcptasks, or removes it again.
.DESCRIPTION
  Uses the admin REST API of the throwaway Keycloak (admin of realm master, client admin-cli). Prints key ids and priorities only,
  never a token. The new key has priority 200, higher than the built-in key (100), so new access tokens are signed with it.
.PARAMETER Remove
  Remove the key this script added earlier (the built-in key stays).
.PARAMETER Status
  Only list the realm's active signing keys (id and priority).
#>
[CmdletBinding()]
param([switch]$Remove, [switch]$Status)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$kc = "http://127.0.0.1:$($script:KeycloakPort)"
$name = 'inspector-e2e-rotated'

function Get-AdminToken {
    $body = @{ grant_type = 'password'; client_id = 'admin-cli'; username = $script:KeycloakAdmin; password = $script:KeycloakAdminPassword }
    try { return (Invoke-RestMethod -Method Post -Uri "$kc/realms/master/protocol/openid-connect/token" -Body $body -UseBasicParsing).access_token }
    catch { throw "Cannot get an admin token from $kc (is the environment running with -WithAuth?): $($_.Exception.Message)" }
}
function Show-Keys($headers) {
    $keys = Invoke-RestMethod -Uri "$kc/admin/realms/mcptasks/keys" -Headers $headers -UseBasicParsing
    Write-Host 'Signing keys of realm mcptasks (RS256):'
    $keys.keys | Where-Object { $_.algorithm -eq 'RS256' -and $_.use -eq 'SIG' } | Sort-Object { -[int]$_.providerPriority } | ForEach-Object {
        $active = if ($keys.active.RS256 -eq $_.kid) { '  <- signs new tokens' } else { '' }
        Write-Host ("  kid {0}  priority {1}  {2}{3}" -f $_.kid, $_.providerPriority, $_.status, $active)
    }
}

$token = Get-AdminToken
$headers = @{ Authorization = "Bearer $token" }
$realm = Invoke-RestMethod -Uri "$kc/admin/realms/mcptasks" -Headers $headers -UseBasicParsing
$existing = @(Invoke-RestMethod -Uri "$kc/admin/realms/mcptasks/components?type=org.keycloak.keys.KeyProvider&name=$name" -Headers $headers -UseBasicParsing | Where-Object { $_.name -eq $name })

if ($Status) { Show-Keys $headers; exit 0 }

if ($Remove) {
    if ($existing.Count -eq 0) { Write-Host 'No key added by this script is present; nothing to remove.'; Show-Keys $headers; exit 0 }
    foreach ($c in $existing) { Invoke-RestMethod -Method Delete -Uri "$kc/admin/realms/mcptasks/components/$($c.id)" -Headers $headers -UseBasicParsing | Out-Null }
    Write-Host 'Removed the added key.' -ForegroundColor Green
    Show-Keys $headers
    Write-Host @'

What to do and expect:
  - Tokens already issued with the removed key stay valid in the sample until it refreshes its cached keys: at most
    KeyRefreshIntervalMinutes (default 15) plus about 60 seconds, started by a request. A restart of the sample ends it at once.
  - In the Inspector: run "whoami" now (still accepted, signed by the removed key), run it again after about 16 minutes while the
    old token is valid; or sign in again: new tokens are signed with the built-in key. A request refused with 401 makes the
    Inspector refresh or sign in again. See docs/guides/authentication.md, "Key rotation and revocation".
'@
    exit 0
}

if ($existing.Count -gt 0) { Write-Host 'A key added by this script is already present (run with -Remove first to add another).' -ForegroundColor Yellow; Show-Keys $headers; exit 0 }
$component = @{ name = $name; providerId = 'rsa-generated'; providerType = 'org.keycloak.keys.KeyProvider'; parentId = $realm.id; config = @{ priority = @('200') } } | ConvertTo-Json -Depth 5
Invoke-RestMethod -Method Post -Uri "$kc/admin/realms/mcptasks/components" -Headers $headers -ContentType 'application/json' -Body $component -UseBasicParsing | Out-Null
Write-Host 'Added a new RSA signing key (priority 200).' -ForegroundColor Green
Show-Keys $headers
Write-Host @'

What to do and expect:
  - New tokens carry the new key id. The sample knows only the old key until it refreshes: a token with an unknown key id is
    refused (401) and starts a background refresh, at most one per UnknownKeyRefreshSeconds (default 30). The first call
    with a new token may fail; a retry a second or two later works.
  - In the Inspector: Clear OAuth state and disconnect, connect again (Keycloak signs you in without a password), then run
    "whoami"; if it fails, run it again after a few seconds. (A token issued before the rotation stays valid: the old key is still there.)
  - Then run this script with -Remove to take the new key away; the sample refuses tokens signed with it after about
    KeyRefreshIntervalMinutes (default 15) plus 60 seconds. Details: docs/guides/authentication.md, "Key rotation and revocation".
'@
