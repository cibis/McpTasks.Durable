# Sweeper (CLD-016): deletes resource groups tagged purpose=mcptasks-ci whose `expires` tag has passed, and
# resource groups tagged purpose=mcptasks-dev (on-demand developer environments, CLD-045) whose `expires` tag
# passed more than -DevGraceHours (default 12) hours ago. It only sees the subscription its identity is in.
#
#   powershell -File eng/azure/Remove-ExpiredRuns.ps1 [-DryRun] [-DevGraceHours 12]
#
# A group without a parsable `expires` tag is reported and left alone. It also purges the soft-deleted Key
# Vaults of the CI naming pattern that earlier runs left (CLD-043). Needs `az login`.

[CmdletBinding()]
param([switch]$DryRun, [datetime]$Now = [datetime]::UtcNow, [ValidateRange(1, 168)][int]$DevGraceHours = 12)

$ErrorActionPreference = 'Continue'
. "$PSScriptRoot/AzureCommon.ps1"

# Pure: groups is the parsed output of `az group list` (objects with name and tags).
# Returns objects { Name; Expires; Purpose } for expired groups, and { Name; Reason } in $Skipped.
# A CI group (purpose=mcptasks-ci) is expired when its `expires` tag is past. A developer environment
# (purpose=mcptasks-dev, CLD-045) only DevGrace hours after it, so one in use is not deleted at the minute it expires.
function Get-ExpiredGroups {
    param([object[]]$Groups, [datetime]$Now, [ref]$Skipped, [int]$DevGrace = 12)
    $expired = @()
    $skip = @()
    foreach ($g in @($Groups | Where-Object { $_ })) {
        $tags = $g.tags
        if (-not $tags -or ($tags.purpose -ne 'mcptasks-ci' -and $tags.purpose -ne 'mcptasks-dev')) { continue }
        $grace = if ($tags.purpose -eq 'mcptasks-dev') { $DevGrace } else { 0 }
        $parsed = [datetime]::MinValue
        $text = [string]$tags.expires
        $ok = [datetime]::TryParse($text, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal,
            [ref]$parsed)
        if (-not $ok) { $skip += [pscustomobject]@{ Name = $g.name; Reason = "unparsable expires '$text'" }; continue }
        if ($parsed.AddHours($grace) -lt $Now.ToUniversalTime()) {
            $expired += [pscustomobject]@{ Name = $g.name; Expires = $parsed; Purpose = [string]$tags.purpose }
        }
    }
    if ($Skipped) { $Skipped.Value = $skip }
    return $expired
}

if ($MyInvocation.InvocationName -ne '.') {
    $groups = @()
    foreach ($purposeTag in 'mcptasks-ci', 'mcptasks-dev') {
        $json = Invoke-Az -Arguments @('group', 'list', '--tag', "purpose=$purposeTag", '--output', 'json')
        $groups += @(($json -join "`n") | ConvertFrom-Json)
    }
    $skipped = $null
    $expired = Get-ExpiredGroups -Groups @($groups) -Now $Now -Skipped ([ref]$skipped) -DevGrace $DevGraceHours
    foreach ($s in @($skipped)) { Write-Host "::warning::Not deleted, $($s.Name): $($s.Reason)" }
    $failed = 0
    # Deleting a group leaves its Key Vault soft-deleted (the delete below is asynchronous, so the vault of a
    # group deleted now is purged by the next hourly run): purge every soft-deleted vault of the CI naming
    # pattern (CLD-043).
    $sweepable = @(Get-SweepableDeletedVaults -Deleted (Get-DeletedVaults))
    foreach ($v in $sweepable) { Write-Host "Soft-deleted CI vault: $($v.name)" }
    $failed += Clear-DeletedVaults -Vaults $sweepable -DryRun:$DryRun
    if (-not $expired) { Write-Host 'No expired run groups.'; if ($failed) { exit 1 }; exit 0 }
    foreach ($e in $expired) {
        Write-Host "Expired $($e.Name) (expires $($e.Expires.ToString('o')))"
        if ($DryRun) { Invoke-Az -DryRun -Arguments @('group', 'delete', '--name', $e.Name, '--yes', '--no-wait'); continue }
        Invoke-Az -AllowFailure -Arguments @('group', 'delete', '--name', $e.Name, '--yes', '--no-wait') | Out-Null
        if ($LASTEXITCODE -ne 0) { $failed++ }
    }
    if ($failed) { exit 1 }
    exit 0
}
