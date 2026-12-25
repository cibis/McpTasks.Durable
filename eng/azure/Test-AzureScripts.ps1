# Self-tests of the Azure CI scripts and templates. No Azure, no network, no Pester.
#
#   powershell -File eng/azure/Test-AzureScripts.ps1 [-SkipBicep]
#
# Exit 0 when every check passes. `az bicep build` and `lint` run offline when az is installed.

[CmdletBinding()]
param([switch]$SkipBicep)

$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$script:pass = 0
$script:fail = 0
# The shell that runs the child scripts: pwsh on PowerShell 7 (the Linux runner of pr.yml has no `powershell`).
$psExe = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }

function Assert-True([bool]$Condition, [string]$Name) {
    if ($Condition) { $script:pass++; Write-Host "  ok   $Name" }
    else { $script:fail++; Write-Host "  FAIL $Name" }
}
function Assert-Throws([scriptblock]$Block, [string]$Pattern, [string]$Name) {
    $msg = $null
    try { & $Block | Out-Null } catch { $msg = $_.Exception.Message }
    Assert-True ($null -ne $msg -and $msg -match $Pattern) "$Name (threw: $msg)"
}
function Read-Text([string]$Relative) { return [IO.File]::ReadAllText((Join-Path $repo $Relative)) }

# The scripts under test, dot-sourced once (their main blocks do not run when dot-sourced).
. (Join-Path $PSScriptRoot 'AzureCommon.ps1')
. (Join-Path $PSScriptRoot 'Get-RunCostEstimate.ps1')
. (Join-Path $PSScriptRoot 'Remove-ExpiredRuns.ps1')
. (Join-Path $PSScriptRoot 'New-GroupMatrix.ps1')
. (Join-Path $PSScriptRoot 'Test-AzureClean.ps1')
. (Join-Path $PSScriptRoot 'Invoke-AzureFullGroup.ps1')
. (Join-Path $PSScriptRoot 'Test-KeyRingProtected.ps1')
. (Join-Path $PSScriptRoot 'AzureEnvCommon.ps1')

$prices = Get-Content (Join-Path $repo 'deploy/azure/prices.json') -Raw | ConvertFrom-Json

Write-Host '== run IDs and names (CLD-012)'
Assert-True (Test-RunId '123456789-1') 'github style run id'
Assert-True (-not (Test-RunId 'Bad_ID')) 'rejects underscore and capitals'
Assert-True (-not (Test-RunId '')) 'rejects empty'
Assert-True (-not (Test-RunId ('a' * 25))) 'rejects 25 characters'
Assert-True ((Get-RunNames 'r1').ResourceGroup -ceq 'rg-mcptasks-r1') 'resource group name'
$pw = New-SqlAdminPassword
Assert-True ($pw -cmatch '^[A-Za-z0-9]{32}$') 'password is 32 alphanumeric characters'
Assert-True ($pw -cmatch '[A-Z]' -and $pw -cmatch '[a-z]' -and $pw -cmatch '[0-9]') 'password has upper, lower and digit'
Assert-True ($pw -cne (New-SqlAdminPassword)) 'passwords differ'

Write-Host '== cost guard (CLD-017)'
$full = Get-RunCostEstimate -Usage (New-StandardUsage -Tier 'full' -Groups 4 -GroupSku 'S2' -Stage2 $false) -Prices $prices
Write-Host ("       standard full run (no stage 2): {0} USD, {1} databases" -f $full.AzureUsd, $full.DatabaseCount)
Assert-True ($full.AzureUsd -le 1.00) 'standard full run estimates at most 1.00 USD'
Assert-True ($full.AzureUsd -gt 0.3) 'standard full run estimate is plausible (above 0.30)'
Assert-True ($full.DatabaseCount -le 5) 'standard full run has at most 5 databases (fast + 4 groups)'
$st2 = Get-RunCostEstimate -Usage (New-StandardUsage -Tier 'full' -Groups 4 -GroupSku 'S2' -Stage2 $true) -Prices $prices
Write-Host ("       full run with stage 2 (90 min): {0} USD, {1} databases" -f $st2.AzureUsd, $st2.DatabaseCount)
Assert-True ($st2.DatabaseCount -le 6) 'full run with stage 2 has at most 6 databases'
Assert-True ($st2.AzureUsd -gt 0.90 -and $st2.AzureUsd -le 1.00) "stage 2 at 90 minutes is estimated at 0.9811 USD, inside the default budget: no environment fee ($($st2.AzureUsd))"
Assert-True ([double]$prices.containerApps.environmentPerHour -eq 0) 'the Container Apps environment fee is 0 (Consumption-only environment, no fee on the real bill)'
Assert-True (-not (@($st2.Lines | Where-Object { $_.Item -match 'environment' }).Count)) 'the stage 2 estimate has no environment line'
$hostHour = Get-EnvCost -ProfileName hosting -Databases 1 -Sku S1 -ExpiresHours 8 -Prices $prices
Assert-True ([math]::Abs($hostHour.PerHourUsd - 0.1886) -lt 0.0005) "the hosting estimate per hour no longer includes an environment fee (0.1886, was 0.2886; $($hostHour.PerHourUsd))"
$st2s1 = Get-RunCostEstimate -Usage (New-StandardUsage -Tier 'full' -Groups 4 -GroupSku 'S2' -Stage2 $true -SystemSku 'S1') -Prices $prices
Assert-True ($st2s1.AzureUsd -gt 0.80 -and $st2s1.AzureUsd -lt $st2.AzureUsd) "stage 2 with an S1 system database is cheaper than with S2 ($($st2s1.AzureUsd))"
$st2s40 = Get-RunCostEstimate -Usage (New-StandardUsage -Tier 'full' -Groups 4 -GroupSku 'S2' -Stage2 $true -SystemMinutes 40) -Prices $prices
Assert-True ($st2s40.AzureUsd -le 1.00) "stage 2 of 40 minutes fits 1.00 USD ($($st2s40.AzureUsd))"
$st2long = Get-RunCostEstimate -Usage (New-StandardUsage -Tier 'full' -Groups 4 -GroupSku 'S2' -Stage2 $true -SystemMinutes 150) -Prices $prices
Assert-True ($st2long.AzureUsd -gt $st2.AzureUsd) 'a longer system stage costs more (started hours of database and environment)'
$fast = Get-RunCostEstimate -Usage (New-StandardUsage -Tier 'fast') -Prices $prices
Assert-True ([math]::Abs($fast.AzureUsd - 0.1008) -lt 0.0005) 'fast tier (one S2 database) is about 0.10 USD'
$s3 = [pscustomobject]@{ databases = @(1..5 | ForEach-Object { [pscustomobject]@{ name = "d$_"; sku = 'S3'; hours = 1 } }); containerApps = @(); environmentHours = 0; runnerMinutes = 0 }
$s3e = Get-RunCostEstimate -Usage $s3 -Prices $prices
Assert-True ($s3e.AzureUsd -gt 1.00) "five S3 databases exceed the budget ($($s3e.AzureUsd) USD)"
$part = [pscustomobject]@{ databases = @([pscustomobject]@{ name = 'a'; sku = 'S1'; hours = 0.1 }); containerApps = @(); environmentHours = 0; runnerMinutes = 100 }
$pe = Get-RunCostEstimate -Usage $part -Prices $prices
Assert-True ([math]::Abs($pe.AzureUsd - 0.0403) -lt 0.0005) 'a database is billed per started hour'
Assert-True ($pe.RunnerMinutes -eq 100 -and $pe.RunnerUsd -gt 0) 'runner minutes are reported separately'
$guard = & $psExe -NoProfile -File (Join-Path $PSScriptRoot 'Get-RunCostEstimate.ps1') -Tier full -Groups 4 -Stage2 -BudgetUsd 0.10 2>&1
Assert-True ($LASTEXITCODE -eq 1) 'the script exits 1 above the budget'
$null = & $psExe -NoProfile -File (Join-Path $PSScriptRoot 'Get-RunCostEstimate.ps1') -Tier full -Groups 4
Assert-True ($LASTEXITCODE -eq 0) 'the script exits 0 for the standard full run'
$null = & $psExe -NoProfile -File (Join-Path $PSScriptRoot 'Get-RunCostEstimate.ps1') -Tier full -Groups 4 -Stage2
Assert-True ($LASTEXITCODE -eq 0) 'the script exits 0 for stage 2 at the default 1.00 budget (estimate 0.9811, no environment fee)'
$null = & $psExe -NoProfile -File (Join-Path $PSScriptRoot 'Get-RunCostEstimate.ps1') -Tier full -Groups 4 -Stage2 -BudgetUsd 1.20
Assert-True ($LASTEXITCODE -eq 0) 'the script exits 0 for stage 2 with a deliberately raised budget'

Write-Host '== script invocations in azure.yml (typo class: glued flags)'
$azureYmlLines = (Read-Text '.github/workflows/azure.yml') -split "`r?`n"
$dbCalls = @($azureYmlLines | Where-Object { $_ -match 'New-RunDatabase\.ps1' })
Assert-True ($dbCalls.Count -ge 1) 'azure.yml invokes New-RunDatabase.ps1'
foreach ($call in $dbCalls) {
    Assert-True ($call -cmatch '(^|\s)-Sku\s+(S0|S1|S2)(\s|$)') "New-RunDatabase.ps1 call has -Sku S0, S1 or S2 as its own token: $($call.Trim())"
}
$glued = @()
foreach ($line in ($azureYmlLines | Where-Object { $_ -match '\.ps1(\s|$)' })) {
    foreach ($tok in ($line.Trim() -split '\s+')) {
        # a value token with a flag glued to its end, e.g. S2-ProbeEgress (script paths and Verb-Noun calls in parentheses are excluded)
        if ($tok -cmatch '^[A-Za-z0-9][^\s/()]*-[A-Z][A-Za-z]+$' -and $tok -notmatch '\.ps1$') { $glued += $tok }
    }
}
Assert-True ($glued.Count -eq 0) "no script call in azure.yml has a flag glued to a value ($($glued -join ', '))"

Write-Host '== splatting in the workflows'
$wfText = (Get-ChildItem (Join-Path $repo '.github/workflows') -Filter *.yml | ForEach-Object { [IO.File]::ReadAllText($_.FullName) }) -join "`n"
Assert-True ($wfText -notmatch '=\s*@\(\s*''-[A-Za-z]') 'no workflow builds an array of -Param strings (an array splat binds positionally)'
Assert-True ($wfText -match '\$a\s*=\s*@\{\s*Tier\s*=' -and $wfText -match '\$a\.Groups\s*=\s*\[int\]' -and $wfText -match '\$a\.Stage2\s*=\s*\$true') 'the cost estimate step splats a hashtable'
$splat = @{ Tier = 'full'; Groups = [int]'4'; Stage2 = $true }
$splatOut = & (Join-Path $PSScriptRoot 'Get-RunCostEstimate.ps1') @splat -BudgetUsd 1.20 *>&1 | Out-String
Assert-True ($splatOut -notmatch 'Cannot validate argument' -and $splatOut -match '0\.98') 'the hashtable shape binds Tier, Groups and Stage2 in Get-RunCostEstimate.ps1'
$splatF = @{ Tier = 'fast' }
$splatFast = & (Join-Path $PSScriptRoot 'Get-RunCostEstimate.ps1') @splatF *>&1 | Out-String
Assert-True ($splatFast -notmatch 'Cannot validate argument') 'the fast tier binds with a hashtable'

Write-Host '== SQL server connection policy (CLD-002)'
$sqlBicep = Read-Text 'deploy/azure/modules/sql-server.bicep'
Assert-True ($sqlBicep -match "Microsoft\.Sql/servers/connectionPolicies@") 'sql-server.bicep declares the connection policy resource'
Assert-True ($sqlBicep -match "name:\s*'default'" -and $sqlBicep -match "connectionType:\s*'Proxy'") 'the connection policy is default with connectionType Proxy'

Write-Host '== key vault cost (CLD-017)'
$kvLine = @($st2.Lines | Where-Object { $_.Item -like 'key vault*' })
Assert-True ($kvLine.Count -eq 1 -and [math]::Abs($kvLine[0].Usd - 0.03) -lt 0.0001) 'stage 2 estimate shows the Key Vault: 10 000 operations = 0.03 USD'
Assert-True (@($full.Lines | Where-Object { $_.Item -like 'key vault*' }).Count -eq 0) 'a run without stage 2 has no vault and no Key Vault line'
Assert-True ($prices.keyVault.operationsPer10000 -eq 0.03 -and $prices.keyVault.monthlyPerSoftwareKey -eq 0) 'prices.json: 0.03 USD per 10 000 operations, no monthly fee for software keys'

Write-Host '== sweeper (CLD-016)'
$now = [datetime]::Parse('2026-12-02T12:00:00Z', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal)
$fixture = @'
[
 {"name":"rg-mcptasks-old","tags":{"purpose":"mcptasks-ci","run-id":"old","expires":"2026-12-02T09:00:00Z","owner":"x"}},
 {"name":"rg-mcptasks-new","tags":{"purpose":"mcptasks-ci","run-id":"new","expires":"2026-12-02T15:00:00Z","owner":"x"}},
 {"name":"rg-other-old","tags":{"purpose":"something-else","expires":"2020-01-01T00:00:00Z"}},
 {"name":"rg-untagged"},
 {"name":"rg-mcptasks-bad","tags":{"purpose":"mcptasks-ci","expires":"soon"}},
 {"name":"rg-mcptasks-noexp","tags":{"purpose":"mcptasks-ci"}}
]
'@ | ConvertFrom-Json
$skipped = $null
$expired = @(Get-ExpiredGroups -Groups $fixture -Now $now -Skipped ([ref]$skipped))
Assert-True ($expired.Count -eq 1 -and $expired[0].Name -eq 'rg-mcptasks-old') 'only the expired group with the right tag is picked'
Assert-True (@($skipped).Count -eq 2) 'groups with an unparsable or missing expires are reported, not deleted'

Write-Host '== clean verdict (CLD-014, CLD-015)'
Assert-True ((Get-CleanVerdict -GroupExists $false).Clean) 'nothing left is clean'
Assert-True (-not (Get-CleanVerdict -GroupExists $true).Clean) 'an existing group is not clean'
Assert-True (-not (Get-CleanVerdict -GroupExists $false -TaggedResources @([pscustomobject]@{ id = '/x' })).Clean) 'a tagged resource is not clean'

Write-Host '== soft-deleted Key Vault (CLD-043)'
$kvName = Get-KeyVaultName 'r1'
Assert-True ($kvName -cmatch '^kv-mt-[0-9a-f]{16}$' -and $kvName.Length -le 24) 'vault name is kv-mt- plus 16 hex characters, at most 24 characters'
Assert-True ($kvName -ceq (Get-KeyVaultName 'r1') -and $kvName -cne (Get-KeyVaultName 'r2')) 'vault name is stable per run ID and differs between runs'
Assert-True ((Get-RunNames ('a' * 24)).KeyVault.Length -le 24) 'a 24 character run ID still gives a valid vault name'
Assert-True ((Get-RunNames 'r1').KeyVault -ceq $kvName) 'Get-RunNames carries the vault name'
$deletedFixture = @"
[
 {"name":"$kvName","properties":{"location":"westeurope","deletionDate":"2026-12-02T10:00:00Z"}},
 {"name":"kv-mt-0123456789abcdef","properties":{"location":"westeurope","tags":{"purpose":"mcptasks-ci","run-id":"r9"}}},
 {"name":"kv-renamed","properties":{"location":"westeurope","tags":{"purpose":"mcptasks-ci","run-id":"r1"}}},
 {"name":"kv-mt-fedcba9876543210","properties":{"location":"westeurope","tags":{"purpose":"somebody-else"}}},
 {"name":"kv-prod-secrets","properties":{"location":"westeurope"}}
]
"@ | ConvertFrom-Json
$mine = @(Get-RunDeletedVaults -Deleted $deletedFixture -RunId 'r1')
Assert-True ($mine.Count -eq 2 -and ($mine.name -contains $kvName) -and ($mine.name -contains 'kv-renamed')) 'the run is matched by the vault name from its run ID, or by its run-id tag when the service returns tags'
Assert-True (@(Get-RunDeletedVaults -Deleted $deletedFixture -RunId 'r5').Count -eq 0) 'another run has no deleted vault'
$dirty = Get-CleanVerdict -GroupExists $false -DeletedVaults $mine
Assert-True ((-not $dirty.Clean) -and ($dirty.Leftovers -join ' ') -match 'soft-deleted key vault') 'a soft-deleted vault of the run is NOT clean until purged'
Assert-True ((Get-CleanVerdict -GroupExists $false -DeletedVaults @()).Clean) 'no soft-deleted vault is clean'
$sweep = @(Get-SweepableDeletedVaults -Deleted $deletedFixture)
Assert-True ($sweep.Count -eq 2 -and ($sweep.name -contains $kvName) -and ($sweep.name -contains 'kv-mt-0123456789abcdef')) 'the sweeper purges only soft-deleted vaults of the CI name pattern (and not tagged for something else)'
$downText = Read-Text 'eng/azure/Invoke-AzureDown.ps1'
Assert-True ($downText -match 'Clear-DeletedVaults' -and $downText -match 'Get-RunDeletedVaults') 'Invoke-AzureDown.ps1 purges the run vault'
Assert-True ((Read-Text 'eng/azure/Remove-ExpiredRuns.ps1') -match 'Get-SweepableDeletedVaults') 'the sweeper purges soft-deleted vaults'
Assert-True ((Read-Text 'eng/azure/Test-AzureClean.ps1') -match 'Get-RunDeletedVaults') 'Test-AzureClean.ps1 looks for the soft-deleted vault'
Assert-True ((Read-Text 'eng/azure/Invoke-AzureUp.ps1') -match 'keyVaultName\s*=') 'Invoke-AzureUp.ps1 passes the vault name'

Write-Host '== key ring protection check (CLD-042)'
# Fixtures are constructed from the package Azure.Extensions.AspNetCore.DataProtection.Keys 1.6.5 (strings of the
# assembly) and the Data Protection framework; they are constructed, not captured from a real ring.
$ns = 'http://schemas.asp.net/2015/03/dataProtection'
$protectedKey = '<key id="k1" version="1"><creationDate>2026-12-02T00:00:00Z</creationDate><descriptor deserializerType="X"><descriptor><encryption algorithm="AES_256_CBC"/><validation algorithm="HMACSHA256"/>' +
    '<encryptedSecret decryptorType="Azure.Extensions.AspNetCore.DataProtection.Keys.AzureKeyVaultXmlDecryptor, Azure.Extensions.AspNetCore.DataProtection.Keys" xmlns="' + $ns + '">' +
    '<encryptedKey xmlns=""><!-- This key is encrypted with Azure Key Vault. --><key>AAAA</key><iv>BBBB</iv><value>CCCC</value></encryptedKey></encryptedSecret></descriptor></descriptor></key>'
$plainKey = '<key id="k2" version="1"><creationDate>2026-12-02T00:00:00Z</creationDate><descriptor deserializerType="X"><descriptor><encryption algorithm="AES_256_CBC"/><validation algorithm="HMACSHA256"/>' +
    '<masterKey p4:requiresEncryption="true" xmlns:p4="' + $ns + '"><!-- Warning: the key below is in an unencrypted form. --><value>QUJD</value></masterKey></descriptor></descriptor></key>'
$revocation = '<revocation version="1"><revocationDate>2026-12-02T00:00:00Z</revocationDate><key id="k0"/><reason>test</reason></revocation>'
$dpapiKey = $protectedKey.Replace('Azure.Extensions.AspNetCore.DataProtection.Keys.AzureKeyVaultXmlDecryptor, Azure.Extensions.AspNetCore.DataProtection.Keys', 'Microsoft.AspNetCore.DataProtection.XmlEncryption.DpapiNGXmlDecryptor, Microsoft.AspNetCore.DataProtection')
$leftover = $protectedKey.Replace('<encryptedSecret', '<masterKey/><encryptedSecret')
$legacyName = $protectedKey.Replace('Azure.Extensions.AspNetCore.DataProtection.Keys.AzureKeyVaultXmlDecryptor, Azure.Extensions.AspNetCore.DataProtection.Keys', 'Microsoft.AspNetCore.DataProtection.AzureKeyVault.AzureKeyVaultXmlDecryptor, Microsoft.AspNetCore.DataProtection.AzureKeyVault')
$ok = Test-KeyRingXml -Xml @($protectedKey, $revocation)
Assert-True ($ok.Protected -and $ok.KeyCount -eq 1) 'a wrapped key and a revocation row are protected'
Assert-True ((Test-KeyRingXml -Xml @($protectedKey, $protectedKey)).Protected) 'several wrapped keys are protected'
Assert-True ((Test-KeyRingXml -Xml @($legacyName)).Protected) 'the pre-2.0 decryptor type name is accepted'
$bad = Test-KeyRingXml -Xml @($plainKey)
Assert-True ((-not $bad.Protected) -and ($bad.Problems -join ' ') -match 'masterKey') 'an unprotected ring (plain masterKey) fails and says why'
Assert-True (-not (Test-KeyRingXml -Xml @($protectedKey, $plainKey)).Protected) 'one plain key among wrapped ones fails'
Assert-True (-not (Test-KeyRingXml -Xml @($dpapiKey)).Protected) 'another decryptor type fails'
Assert-True (-not (Test-KeyRingXml -Xml @($leftover)).Protected) 'a wrapped key that still holds a masterKey element fails'
Assert-True (-not (Test-KeyRingXml -Xml @()).Protected) 'an empty ring fails (migrate must have created the first key)'
Assert-True (-not (Test-KeyRingXml -Xml @($revocation)).Protected) 'a ring with only revocations fails'
Assert-True (-not (Test-KeyRingXml -Xml @('not xml')).Protected) 'unparsable XML fails'
Assert-True ((Read-Text 'eng/azure/Test-KeyRingProtected.ps1') -match 'mcp_server\.data_protection_keys') 'the script reads the sample key ring table'

Write-Host '== group matrix (CLD-018)'
$good = '{"groups":[{"name":"g1","classes":["A.B","A.C"]},{"name":"g2","classes":["A.D"]}],"ownServer":["A.E"]}' | ConvertFrom-Json
$m = New-GroupMatrix -Doc $good | ConvertFrom-Json
Assert-True (@($m.include).Count -eq 2 -and $m.include[0].name -eq 'g1' -and $m.include[0].classes -eq 2) 'matrix has one entry per group'
Assert-Throws { New-GroupMatrix -Doc ('{"groups":[{"name":"g1","classes":[]}]}' | ConvertFrom-Json) } 'empty' 'empty group fails'
Assert-Throws { New-GroupMatrix -Doc ('{"groups":[]}' | ConvertFrom-Json) } 'no groups' 'no groups fails'
$five = '{"groups":[' + ((1..5 | ForEach-Object { '{"name":"g' + $_ + '","classes":["C' + $_ + '"]}' }) -join ',') + ']}'
Assert-Throws { New-GroupMatrix -Doc ($five | ConvertFrom-Json) } 'at most 4' '5 groups fail (1 fast + 4 groups + 1 system = 6 databases)'
$four = '{"groups":[' + ((1..4 | ForEach-Object { '{"name":"g' + $_ + '","classes":["C' + $_ + '"]}' }) -join ',') + ']}'
Assert-True ((New-GroupMatrix -Doc ($four | ConvertFrom-Json)) -match 'g4') '4 groups pass'
# The real file of the tests module: accepted when it has at most 4 groups; otherwise reported here.
$realFile = Join-Path $repo 'tests/McpTasks.Durable.SqlServer.Tests/azure-groups.json'
if (Test-Path $realFile) {
    $real = Get-Content $realFile -Raw | ConvertFrom-Json
    $realCount = @($real.groups).Count
    Write-Host "       real azure-groups.json has $realCount groups"
    if ($realCount -le 4) { Assert-True ((New-GroupMatrix -Doc $real) -match 'g1') 'the matrix script accepts the real azure-groups.json' }
    else { Write-Host "  WARN the real azure-groups.json has $realCount groups (the tests module must rebalance to 4); the plan job would fail until then" }
}
else { Write-Host '       azure-groups.json not found: real-file check skipped' }
# Under $ErrorActionPreference Stop, Windows PowerShell 5.1 turns the native stderr of this call into a terminating error.
$ErrorActionPreference = 'Continue'
$viaScript = & $psExe -NoProfile -File (Join-Path $PSScriptRoot 'New-GroupMatrix.ps1') -GroupsFile (Join-Path ([IO.Path]::GetTempPath()) 'no-such-groups.json') 2>&1
$matrixExit = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
Assert-True ($matrixExit -ne 0) 'the matrix script fails for a missing file'
Assert-Throws { New-GroupMatrix -Doc ('{"groups":[{"name":"g1","classes":["A"]},{"name":"g2","classes":["A"]}]}' | ConvertFrom-Json) } 'listed twice' 'a class in two groups fails'
Assert-Throws { New-GroupMatrix -Doc ('{"groups":[{"name":"g1","classes":["A"]}],"ownServer":["A"]}' | ConvertFrom-Json) } 'listed twice' 'a class in a group and in ownServer fails'

Write-Host '== full group arguments (CLD-019)'
$args1 = Get-FullGroupArguments -Classes @('N.A', 'N.B') -NoBuild $true
Assert-True (($args1 -join ' ') -ceq 'test --project tests/McpTasks.Durable.SqlServer.Tests --no-build --filter-class N.A --filter-class N.B --filter-not-trait Server=Own') 'one --filter-class per class and the Server=Own exclusion'
$fastText = Read-Text 'eng/test-azure-fast.ps1'
Assert-True ($fastText -notmatch 'PostgreSql\.Tests') 'test-azure-fast.ps1 has no PostgreSQL step'
Assert-True ($fastText -match 'MCPTASKS_SQLSERVER_CONNECTION is not set') 'test-azure-fast.ps1 fails clearly without the connection'

Write-Host '== database count limit (CLD-003, CLD-013)'
Assert-Throws { & (Join-Path $PSScriptRoot 'New-RunDatabase.ps1') -RunId r1 -Phase p -Names a, b, c, d, e, f, g -DryRun } '1 to 6' 'a phase of 7 databases is refused'
Assert-True ((Read-Text 'deploy/azure/modules/sql-databases.bicep') -match '@maxLength\(6\)') 'sql-databases.bicep limits the list to 6'

Write-Host '== bootstrap dry run (CLD-011)'
function global:az { throw 'az must not be called in a dry run' }
$out = (& (Join-Path $PSScriptRoot 'Initialize-AzureCi.ps1') -GitHubOwner own -GitHubRepo rep -OwnerId 111 -RepositoryId 222 -SubscriptionId 00000000-0000-0000-0000-000000000000 -Location westeurope -BudgetEmails a@example.invalid *>&1 | Out-String)
Remove-Item -Path "Function:/az" -ErrorAction SilentlyContinue
Assert-True ($out -match 'DRY RUN') 'dry run by default'
Assert-True ($out -match 'federated-credential create' -and $out -match 'role assignment create' -and $out -match 'budget') 'dry run lists app, credentials, role and budget'
Assert-True ($out -notmatch 'must not be called') 'dry run calls no az command'
Assert-True ($out -match '--condition' -and $out -match 'roleAssignments/write' -and $out -match 'ServicePrincipal' -and $out -match 'Key Vault Crypto Service Encryption User') 'dry run shows the role assignment condition (CLD-044)'
Assert-True ($out.Contains('repo:own@111/rep@222:environment:azure"') -and $out.Contains('repo:own@111/rep@222:environment:azure-teardown"')) 'dry run: the credential subjects are the immutable form repo:<owner>@<id>/<repo>@<id>:environment:<env> for azure and azure-teardown (CLD-011)'
Assert-True ($out -notmatch 'repo:own/rep' -and $out -match 'federated-credential delete') 'dry run: no plain-form subject; a credential with another subject is deleted and recreated (CLD-011)'
$init = Read-Text 'eng/azure/Initialize-AzureCi.ps1'
Assert-True ($init -notmatch 'repo:\$GitHubOwner/' -and $init -match 'api\.github\.com/repos/\$GitHubOwner/\$GitHubRepo' -and $init -match 'throw "Cannot read the numeric ids' -and $init -match '\$OwnerId' -and $init -match '\$RepositoryId') 'the subject is never built from the plain names; ids come from the GitHub API or -OwnerId/-RepositoryId, and failing to get them throws (CLD-011)'
Assert-True ($init -match "'federated-credential', 'delete'" -and $init -match '-eq \$subject') 'an existing credential with the same subject is left alone, one with another subject is replaced (CLD-011)'
Assert-True ($init -match "--condition \`$condition --condition-version 2\.0") 'the role assignment is created only with the condition'
$iCreate = $init.IndexOf("'role', 'definition', 'create'"); $iList = $init.IndexOf("'role', 'assignment', 'list'")
Assert-True ($iCreate -ge 0 -and $iList -gt $iCreate -and $init -match 'if \(-not \$roleExists\)') 'the role definition is created before the first lookup of an assignment by role name, which az fails on when the role is missing (CLD-011)'
Assert-True ($init -notmatch "'(Owner|User Access Administrator|Role Based Access Control Administrator)'") 'the CI identity never gets Owner, User Access Administrator or RBAC Administrator'
Assert-True ($init -match '\$maxAttempts = 6' -and $init -match 'attempt -le \$maxAttempts' -and $init -match 'RoleDefinitionDoesNotExist' -and $init -match 'Start-Sleep -Seconds 15') 'the role assignment is retried only for the propagation error, bounded to 6 attempts 15 s apart (CLD-011)'
Write-Host '== role assignment condition (CLD-044)'
$cond = New-RoleAssignmentCondition 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
Assert-True (([regex]::Matches($cond, 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee')).Count -eq 2) 'the condition names the one role ID twice (write request, delete resource)'
Assert-True ($cond -match "ActionMatches\{'Microsoft\.Authorization/roleAssignments/write'\}" -and $cond -match "ActionMatches\{'Microsoft\.Authorization/roleAssignments/delete'\}") 'the condition covers write and delete'
Assert-True ($cond -match "PrincipalType\] ForAnyOfAnyValues:StringEqualsIgnoreCase \{'ServicePrincipal'\}") 'the condition allows service principals only'
Assert-True ($cond -match 'GuidEquals') 'the role ID is compared as a GUID'
Assert-Throws { New-RoleAssignmentCondition "x') OR true" } 'must be a lower case GUID' 'the condition builder refuses a malformed role ID'

Write-Host '== templates and role (CLD-001..010)'
$role = Read-Text 'deploy/azure/foundation/role-definition.json' | ConvertFrom-Json
Assert-True (@($role.Actions | Where-Object { $_ -eq '*' -or $_ -match '^[^/]+/\*$' }).Count -eq 0) 'role has no global or provider-wide wildcard'
$authActions = @($role.Actions | Where-Object { $_ -like 'Microsoft.Authorization*' } | Sort-Object)
Assert-True (($authActions -join ',') -ceq 'Microsoft.Authorization/roleAssignments/delete,Microsoft.Authorization/roleAssignments/read,Microsoft.Authorization/roleAssignments/write,Microsoft.Authorization/roleDefinitions/read') 'the only authorization actions are roleAssignments read/write/delete and roleDefinitions/read (write and delete only with the condition, CLD-044)'
Assert-True (@($role.Actions | Where-Object { $_ -like '*/roleAssignments/*' -and $_ -match '\*' }).Count -eq 0 -and @($role.Actions | Where-Object { $_ -like 'Microsoft.Authorization/*' -and $_ -match '/\*$' }).Count -eq 0) 'no wildcard role-assignment action'
Assert-True ($role.Actions -contains 'Microsoft.KeyVault/locations/deletedVaults/purge/action' -and $role.Actions -contains 'Microsoft.KeyVault/deletedVaults/read') 'role can list and purge soft-deleted vaults (CLD-043)'
Assert-True (@($role.Actions | Where-Object { $_ -like 'Microsoft.KeyVault/vaults/secrets*' -or $_ -like 'Microsoft.KeyVault/vaults/accessPolicies*' }).Count -eq 0 -and $role.DataActions.Count -eq 0) 'role has no Key Vault secret, access policy or data action'
Assert-True ($role.Actions -contains 'Microsoft.ManagedIdentity/userAssignedIdentities/assign/action') 'role can assign the user-assigned identity to the app and job'
$roleRaw = Read-Text 'deploy/azure/foundation/role-definition.json'
Assert-True (-not $roleRaw.Contains('vaults/keys/delete') -and -not $roleRaw.Contains('/*/assign/action')) 'role has no action that Azure rejects: vaults/keys/delete is a data action only, and the identity action is userAssignedIdentities/assign/action'
Assert-True ($role.Description -notmatch '(?i)verify') 'the role description says no "(verify)": its actions were checked against the providers operation lists'
Assert-True ($role.AssignableScopes[0] -match '<subscription-id>') 'role scope is a placeholder'
Assert-True (@($role.Actions | Where-Object { $_ -like '*/query/*' }).Count -eq 0) 'role lists no log query action (CLD-027)'
Assert-True ($role.Actions -contains 'Microsoft.App/containerApps/*') 'role covers container app update, revision restart and replica list (CLD-027)'
foreach ($f in 'eng/azure/Wait-AzureApp.ps1', 'eng/azure/Start-AzureEnv.ps1', 'deploy/azure/main.bicep') {
    Assert-True ((Read-Text $f) -notmatch '(?i)LOG_WORKSPACE|logWorkspace') "$f exports no log workspace ID to tests (CLD-025)"
}
$main = Read-Text 'deploy/azure/main.bicep'
Assert-True ($main -match "targetScope = 'subscription'") 'main.bicep is subscription scope'
foreach ($tag in "param purpose string = 'mcptasks-ci'", 'purpose: purpose', "'run-id': runId", 'expires:', 'owner: owner') { Assert-True ($main.Contains($tag)) "main.bicep tag $tag" }
Assert-True ($main -match 'param expiresHours int = 3') 'expiresHours defaults to 3'
Assert-True ($main -match "(?s)@allowed\(\[\s*'mcptasks-ci'\s*'mcptasks-dev'\s*\]\)\s*param purpose" -and $main -match 'param extraTags object = \{\}' -and $main -match 'union\(extraTags,') 'main.bicep: purpose defaults to the CI value and allows only ci and dev; extra tags never override the standard four (CLD-045)'
$srv = Read-Text 'deploy/azure/modules/sql-server.bicep'
Assert-True ($srv -match "minimalTlsVersion: '1.2'") 'TLS 1.2'
Assert-True ($srv -match 'param allowAzureServices bool = false') 'Azure services rule off by default'
$dbm = Read-Text 'deploy/azure/modules/sql-databases.bicep'
Assert-True ($dbm -match "'S0'" -and $dbm -match "'S1'" -and $dbm -match "'S2'" -and $dbm -notmatch "'S3'\s*\r?\n\s*\]" -and $dbm -match "param sku string = 'S1'") 'sku S0 S1 S2, default S1'
Assert-True ($dbm -match 'param collation string' -and $dbm -notmatch 'elasticPool') 'explicit collation, no elastic pool'
$ca = Read-Text 'deploy/azure/modules/container-apps.bicep'
Assert-True ($ca -match '@minValue\(2\)\s*\r?\nparam minReplicas') 'minReplicas at least 2'
Assert-True ($ca -match '@minLength\(1\)\s*\r?\nparam allowedIpRanges') 'empty ingress restriction refuses to deploy'
Assert-True ($ca -match 'param enableQueueScaling bool = false') 'queue scaling off by default'
Assert-True ($ca -match 'param terminationGracePeriodSeconds int = 330') 'grace period default 330'
Assert-True ($ca -notmatch 'preStop' -and $ca -notmatch 'prestop') 'no preStop hook'
Assert-True ($ca -match '/health/live' -and $ca -match '/health/ready' -and $ca -match "'migrate'") 'probes and migrate command'
$budgetText = Read-Text 'deploy/azure/foundation/budget.bicep'
Assert-True ($budgetText -match "(?s)param purposes array = \[\s*'mcptasks-ci'\s*'mcptasks-dev'\s*\]" -and $budgetText -match 'values: purposes') 'budget filtered to the purpose tag: the CI runs and the developer environments by default (CLD-009)'
$kvb = Read-Text 'deploy/azure/modules/key-vault.bicep'
Assert-True ($kvb -match "name: 'standard'" -and $kvb -match 'enableRbacAuthorization: true' -and $kvb -notmatch 'accessPolicies') 'vault: Standard SKU, RBAC authorization, no access policies (CLD-040)'
Assert-True ($kvb -match 'enableSoftDelete: true' -and $kvb -notmatch 'enablePurgeProtection:\s*(true|false)') 'vault: soft delete on, purge protection left off (an explicit value is refused or breaks teardown)'
Assert-True ($kvb -match "kty: 'RSA'" -and $kvb -match 'keySize: 2048' -and $kvb -match "keyOps: \[\s*'wrapKey'\s*'unwrapKey'\s*\]") 'key: RSA 2048 with only wrapKey and unwrapKey'
Assert-True ($kvb -match 'scope: key' -and $kvb -match 'e147488a-f6f5-4113-8e2d-b22465e65bf6' -and $kvb -match "principalType: 'ServicePrincipal'") 'role assignment at the scope of the key, built-in Crypto Service Encryption User, principal type set'
Assert-True ($kvb -notmatch "'Microsoft\.KeyVault/vaults/secrets" -and $kvb -notmatch 'Microsoft\.KeyVault/vaults/secrets') 'no secret is stored in the vault'
Assert-True ($kvb -match 'Microsoft\.ManagedIdentity/userAssignedIdentities@' -and $kvb -match 'output keyUri string' -and $kvb -match 'output identityClientId string') 'user-assigned identity; outputs the key URI and the client ID'
Assert-True (([regex]::Matches($ca, '(?m)^  identity: identity\s*$')).Count -eq 2) 'the app and the migrate job both carry the user-assigned identity'
Assert-True ($ca -match 'Sample__DataProtection__KeyVaultKeyId' -and $ca -match 'Sample__DataProtection__ManagedIdentityClientId' -and $ca -match '(?s)var commonEnv.*?Sample__DataProtection__KeyVaultKeyId') 'app and job get the key ring settings through the shared environment (CLD-041)'
Assert-True ($main -match "module keyVault 'modules/key-vault\.bicep' = if \(deployHosting\)" -and $main -match 'param keyVaultName string' -and $main -match 'output keyVaultKeyUri string' -and $main -match 'output appIdentityClientId string') 'main.bicep deploys the vault with the hosting and outputs its key URI and the identity client ID'

Write-Host '== workflows (CLD-020..022)'
$wfDir = Join-Path $repo '.github/workflows'
foreach ($f in Get-ChildItem $wfDir -Filter *.yml) {
    $t = [IO.File]::ReadAllText($f.FullName)
    Assert-True ($t -notmatch '(?m)^\s*(pull_request_target)\s*:' ) "$($f.Name): no pull_request_target trigger"
    $jobsAt = $t.IndexOf("`njobs:")
    $body = $t.Substring($jobsAt)
    $blocks = [regex]::Split($body, '(?m)^  (?=[a-z0-9-]+:\s*$)') | Select-Object -Skip 1
    Assert-True ($blocks.Count -ge 1) "$($f.Name): has jobs"
    foreach ($b in $blocks) {
        $jn = ($b -split "`n")[0].Trim().TrimEnd(':')
        Assert-True ($b -match 'timeout-minutes:') "$($f.Name) job $jn has timeout-minutes"
        if ($f.Name -like 'azure*') {
            if ($jn -ne 'plan') { Assert-True ($b -match 'environment: azure(-teardown)?\s') "$($f.Name) job $jn uses an azure environment" }
        }
    }
    $unpinned = @([regex]::Matches($t, '(?m)^\s*(?:-\s+)?uses:\s*(?!\./)(\S+)') | Where-Object { $_.Groups[1].Value -notmatch '^[^@\s]+@[0-9a-f]{40}$' })
    Assert-True ($unpinned.Count -eq 0) "$($f.Name): every action is pinned to a 40-hex commit SHA"
    if ($f.Name -ne 'pr.yml') { Assert-True ($t -match 'repository\.fork') "$($f.Name) does not run for forks (the plan job gates the rest through needs)" }
}
$pr = Read-Text '.github/workflows/pr.yml'
Assert-True ($pr -notmatch 'azure/login' -and $pr -cnotmatch '\$\{\{\s*secrets\.' -and $pr -notmatch 'vars\.') 'pr.yml has no Azure, no secrets'
$authWf = Read-Text '.github/workflows/auth-tests.yml'
$authOn = [regex]::Match($authWf, '(?ms)^on:\s*\r?\n(.*?)^(?=\S)').Groups[1].Value
$authTriggers = @([regex]::Matches($authOn, '(?m)^  ([a-z_]+):') | ForEach-Object { $_.Groups[1].Value })
Assert-True ($authTriggers.Count -eq 1 -and $authTriggers[0] -ceq 'workflow_dispatch') 'auth-tests.yml has only the workflow_dispatch trigger, no automatic one (CLD-055)'
Assert-True ($authWf -match '(?ms)^permissions:\s*\r?\n  contents: read\s*\r?\n(?=\S|\r?\n)' -and $authWf -notmatch '(?m)^\s+(id-token|contents: write|pull-requests|packages|actions|checks|issues):' -and $authWf -notmatch '(?m)^\s+contents:\s*write') 'auth-tests.yml has contents: read only (CLD-055)'
Assert-True ($authWf -notmatch 'azure/login' -and $authWf -cnotmatch '\$\{\{\s*secrets\.' -and $authWf -notmatch 'vars\.' -and $authWf -notmatch '(?m)^\s+environment:') 'auth-tests.yml has no Azure, secret, variable or environment (CLD-055)'
Assert-True ($authWf -match 'includeSlow' -and $authWf -match 'tests/McpTasks\.AuthenticatedSample\.Tests') 'auth-tests.yml has the includeSlow input and runs the authenticated sample tests (CLD-055)'
foreach ($other in 'pr.yml', 'release.yml', 'azure.yml', 'azure-sweeper.yml') { Assert-True ((Read-Text ".github/workflows/$other") -notmatch 'AuthenticatedSample') "$other does not run the authenticated sample tests (CLD-055)" }
$az = Read-Text '.github/workflows/azure.yml'
Assert-True ($az -match '(?m)^  workflow_dispatch:' -and $az -notmatch '(?m)^\s*schedule:' -and $az -notmatch '(?m)^\s*-?\s*cron:' -and $az -notmatch 'AZURE_NIGHTLY' -and $az -notmatch "event_name\s*[=!]=\s*'schedule'") 'azure.yml is started by hand only: workflow_dispatch, no schedule, no cron, no AZURE_NIGHTLY (CLD-021)'
Assert-True ($az -match 'if: \$\{\{ always\(\)') 'azure-down runs always'
Assert-True ($az -notmatch 'secrets\.(?!GITHUB_TOKEN)') 'azure.yml uses no repository secret'
foreach ($v in 'AZURE_CLIENT_ID', 'AZURE_TENANT_ID', 'AZURE_SUBSCRIPTION_ID', 'AZURE_LOCATION') { Assert-True ($az.Contains("vars.$v")) "azure.yml uses vars.$v" }
Assert-True ($az -match '(?m)^run-name:.*inputs\.tier.*github\.sha') 'azure.yml run-name carries the tier and the SHA (CLD-021)'
Assert-True ($az -notmatch '(?i)log-analytics|LOG_WORKSPACE|az monitor|containerapp (job )?logs') 'azure.yml reads no Azure logs (CLD-027)'
Assert-True ($az -match 'azure-system:[\s\S]*?timeout-minutes: 150') 'azure-system timeout is 150 minutes'
Assert-True ($az -notmatch '(?i)restart.{0,20}revision scenario|failover scenario') 'azure.yml promises no stop-a-replica or failover scenario (CLD-028)'
Assert-True (([regex]::Matches($az, 'Test-KeyRingProtected\.ps1')).Count -eq 2) 'azure.yml verifies the key ring twice: after migrate and after the app is up (CLD-042)'
Assert-True ($az.IndexOf('Invoke-AzureMigrate.ps1') -lt $az.IndexOf('Test-KeyRingProtected.ps1') -and $az.LastIndexOf('Wait-AzureApp.ps1') -lt $az.LastIndexOf('Test-KeyRingProtected.ps1')) 'the key ring checks come after migrate and after the app wait'
Assert-True (([regex]::Matches($az, 'New-RunDatabase\.ps1[^\r\n]*-ProbeEgress')).Count -eq 3 -and ([regex]::Matches($az, 'New-RunDatabase\.ps1')).Count -eq 3) 'every New-RunDatabase call of azure.yml probes the runner egress addresses (CLD-065)'

Write-Host '== runner egress addresses (CLD-065)'
. (Join-Path $PSScriptRoot 'Open-RunnerFirewall.ps1')
$refuse = { param($ip) [pscustomobject]@{ Ok = $false; Message = "Cannot open server 'sql-x' requested by the login. Client with IP address '$ip' is not allowed to access the server." } }
$okRes = [pscustomobject]@{ Ok = $true; Message = '' }
Assert-True ((Get-RefusedAddress "Client with IP address '198.51.100.77' is not allowed to access the server.") -eq '198.51.100.77') 'refusal text: the address is parsed'
Assert-True ($null -eq (Get-RefusedAddress "Client with IP address '999.1.1.1' is not allowed") -and $null -eq (Get-RefusedAddress "Client with IP address '0.0.0.0' is not allowed") -and $null -eq (Get-RefusedAddress 'Login failed for user x') -and $null -eq (Get-RefusedAddress "Client with IP address '2001:db8::1' is not allowed")) 'refusal text: invalid, 0.0.0.0, IPv6 and other errors give no address'
Assert-True ((Get-RunnerRuleName 'g3' 2) -ceq 'runner-g3-2') 'extra rule name is runner-<phase>-<n>'
$script:made = New-Object System.Collections.Generic.List[string]
$create = { param($name, $ip) $script:made.Add("$name=$ip") }
$noSleep = { param($s) }
# addresses A and B refuse until their rule exists, then everything works
$script:round = 0
$probeA = { param($c, $p)
    $script:round++
    if ($script:round -eq 1) { return @((1..($c - 2) | ForEach-Object { $okRes }) + (& $refuse '198.51.100.1') + (& $refuse '198.51.100.1') + (& $refuse '198.51.100.2')) }
    return @(1..$c | ForEach-Object { $okRes })
}
$r = Invoke-EgressUnblock -Phase 'g3' -Probe $probeA -CreateRule $create -KnownAddresses @('203.0.113.9') -Sleep $noSleep
Assert-True ($r.Success -and $r.Rules.Count -eq 2 -and $script:made[0] -ceq 'runner-g3-1=198.51.100.1' -and $script:made[1] -ceq 'runner-g3-2=198.51.100.2') 'refused addresses get one rule each, idempotent for repeats'
$script:made.Clear()
$r = Invoke-EgressUnblock -Phase 'g3' -Probe { param($c, $p) @(1..$c | ForEach-Object { & $refuse '203.0.113.9' }) } -CreateRule $create -KnownAddresses @('203.0.113.9') -Sleep $noSleep -DeadlineMinutes 0
Assert-True (-not $r.Success -and $script:made.Count -eq 0 -and $r.Seen -contains '203.0.113.9') 'an address that already has a rule is not created again; a deadline fails the run'
$script:clock = Get-Date
$script:probes = 0
$r = Invoke-EgressUnblock -Phase 'p' -Probe { param($c, $p) $script:probes++; @(1..$c | ForEach-Object { & $refuse '198.51.100.7' }) } -CreateRule $create `
    -Clock { $script:clock } -Sleep { param($s) $script:clock = $script:clock.AddSeconds(60) } -DeadlineMinutes 6
Assert-True (-not $r.Success -and $r.Reason -match '6 minutes' -and $script:probes -ge 5 -and $script:probes -le 9) 'with a fake clock the loop stops after the 6 minute deadline'
$script:made.Clear()
$script:egN = 0
$r = Invoke-EgressUnblock -Phase 'p' -Probe { param($c, $p) $script:egN++; @(1..$c | ForEach-Object { & $refuse ("198.51.100." + (($script:egN * 100 + $_) % 250 + 1)) }) } -CreateRule $create -Sleep $noSleep
Assert-True (-not $r.Success -and $script:made.Count -eq 20 -and $r.Reason -match '20 extra') 'at most 20 extra rules are created'
$r = Invoke-EgressUnblock -Phase 'p' -Probe { param($c, $p) @(1..($c - 24) | ForEach-Object { & $refuse '198.51.100.3' }) + @(1..24 | ForEach-Object { $okRes }) } -CreateRule { param($a, $b) } -Sleep $noSleep -DeadlineMinutes 0
Assert-True (-not $r.Success) '24 consecutive successes are not enough (25 are needed)'
$sum = Format-EgressSummary $r 'p'
Assert-True ($sum -match 'Refused addresses seen' -and $sum -notmatch '(?i)password') 'the summary lists the refused addresses and nothing secret'
$orf = Read-Text 'eng/azure/Open-RunnerFirewall.ps1'
Assert-True ($orf -notmatch '0\.0\.0\.0.{0,40}(create|--start)' -and $orf -notmatch 'Write-Host[^\r\n]*\$conn\b' -and $orf -match 'Write-Mask \$password') 'the probe never opens 0.0.0.0, never prints the connection string, masks the password'
$settext = Read-Text 'deploy/azure/SETUP.md'
Assert-True ($settext -notmatch 'No Key Vault is created' -and $settext -match 'purge protection' -and $settext -match 'Crypto Service Encryption User') 'SETUP.md documents the Key Vault, purge protection and the role (CLD-039, CLD-044)'
Assert-True ($settext -match 'CH-03' -and $settext -match 'LT-L2' -and $settext -match 'does not prove') 'SETUP.md says what the Azure system stage does not prove (CLD-028)'

Write-Host '== on-demand environment: names, limits, region (CLD-045, CLD-046)'
foreach ($ok in 'dev1', 'a', 'a-b', 'team-x-1', ('a' * 16)) { Assert-True (Test-EnvName $ok) "env name '$ok' is valid" }
foreach ($bad in 'Dev', '-a', 'a-', 'a_b', '', ('a' * 17), 'a b', '../x') { Assert-True (-not (Test-EnvName $bad)) "env name '$bad' is refused" }
Assert-Throws { Assert-EnvName 'Bad_Name' } 'Invalid environment name' 'a bad name throws a clear message'
Assert-True ((Get-EnvRunId 'dev1') -ceq 'dev-dev1' -and (Test-RunId (Get-EnvRunId ('a' * 16)))) 'the run ID of an environment is dev-<name> and fits the CI run ID rule'
Assert-True ((Get-RunNames (Get-EnvRunId 'dev1')).ResourceGroup -ceq 'rg-mcptasks-dev-dev1') 'resource group rg-mcptasks-dev-<name>'
Assert-True ((Get-RunNames (Get-EnvRunId 'dev1')).KeyVault -cmatch '^kv-mt-[0-9a-f]{16}$') 'the vault name comes from the existing naming helper'
Assert-True (@(Get-EnvDatabaseNames -ProfileName database -Databases 6).Count -eq 6) 'database profile: up to 6 databases'
Assert-Throws { Get-EnvDatabaseNames -ProfileName database -Databases 7 } 'At most 6' 'database profile: 7 refused'
$hn = @(Get-EnvDatabaseNames -ProfileName hosting -Databases 5)
Assert-True ($hn.Count -eq 6 -and $hn[5] -ceq 'app') 'hosting profile: 5 test databases + app = 6 in total'
Assert-Throws { Get-EnvDatabaseNames -ProfileName hosting -Databases 6 } 'at most 5' 'hosting profile: 6 test databases refused'
Assert-Throws { Resolve-EnvLocation '' } 'No region is chosen yet' 'no location: fails with the message that no region is chosen yet'
Assert-True ((Resolve-EnvLocation 'westeurope') -ceq 'westeurope') 'a location is accepted'
$savedLoc = $env:MCPTASKS_AZURE_LOCATION
$startScript = Join-Path $PSScriptRoot 'Start-AzureEnv.ps1'
$env:MCPTASKS_AZURE_LOCATION = ''
Assert-Throws { & $startScript -Name dev1 -DryRun } 'No region is chosen yet' 'Start-AzureEnv.ps1 without -Location and without MCPTASKS_AZURE_LOCATION fails'
Assert-Throws { & $startScript -Name Bad_Name -Location westeurope -DryRun } 'Invalid environment name' 'Start-AzureEnv.ps1 refuses a bad name'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -Databases 7 -DryRun } 'Databases' 'Start-AzureEnv.ps1 refuses 7 databases'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -ExpiresHours 169 -DryRun } 'ExpiresHours' 'Start-AzureEnv.ps1 refuses more than 168 hours'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -Sku S3 -DryRun } 'Sku' 'Start-AzureEnv.ps1 refuses sku S3'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -Profile hosting -Databases 6 -DryRun } 'at most 5' 'Start-AzureEnv.ps1 refuses 6 test databases with the hosting profile'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -Profile hosting -Image 'bad image;x' -DryRun } 'Invalid -Image' 'Start-AzureEnv.ps1 refuses a malformed -Image'

# Repeatable deployments (CLD-059): a resource that cannot be updated must not carry a value that changes between deployments.
$immutableKinds = 'Microsoft\.KeyVault/vaults/keys', 'Microsoft\.KeyVault/vaults/secrets', 'Microsoft\.Authorization/roleAssignments'
$changing = '(?i)utcNow|baseTime|expiresAt|expiresHours|\btags\b|newGuid'
foreach ($f in Get-ChildItem -Path (Join-Path $repo 'deploy/azure') -Filter '*.bicep' -Recurse) {
    $txt = [IO.File]::ReadAllText($f.FullName)
    if ($f.Name -ne 'main.bicep') { Assert-True ($txt -notmatch '(?i)utcNow|newGuid') "$($f.Name): utcNow()/newGuid() only in main.bicep, as a parameter default for tags" }
    $blocks = [regex]::Split($txt, '(?m)^(?=resource |module |output |var |param |targetScope)')
    foreach ($blk in $blocks) {
        if ($blk -notmatch '^resource\s+(\w+)\s+''([^'']+)''') { continue }
        $rname = $Matches[1]; $rtype = $Matches[2]
        if ($immutableKinds | Where-Object { $rtype -match $_ }) {
            Assert-True ($blk -notmatch $changing) "$($f.Name): $rname ($rtype) is not updatable: no tags and nothing derived from utcNow, newGuid or the expiry"
        }
    }
}
$kvText = Read-Text 'deploy/azure/modules/key-vault.bicep'
Assert-True ($kvText -match "(?s)resource key 'Microsoft\.KeyVault/vaults/keys@[^']+' = \{(?:(?!\n\}).)*name: keyName" -and $kvText -notmatch "(?s)resource key 'Microsoft\.KeyVault/vaults/keys@[^']+' = \{(?:(?!\n\}).)*tags") 'the Key Vault key resource exists and has no tags'
Assert-True ($main -match 'param expiresAt string = ' -and $main -match 'empty\(expiresAt\)') 'main.bicep: the expires tag can be fixed with the parameter expiresAt (CLD-059)'
$dryHost = (& $startScript -Name dev1 -Location canadaeast -Profile hosting -Databases 1 -Sku S1 -DryRun *>&1 | Out-String)
$expiresLines = @([regex]::Matches($dryHost, "parameter expiresAt = '([^']*)'") | ForEach-Object { $_.Groups[1].Value })
Assert-True ($expiresLines.Count -eq 3) 'Start (hosting) makes three deployments of main.bicep'
Assert-True ($expiresLines.Count -gt 0 -and @($expiresLines | Select-Object -Unique).Count -eq 1 -and $expiresLines[0] -cmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$') 'the three deployments of one environment pass the same expires value'
$upDry = (& (Join-Path $PSScriptRoot 'Invoke-AzureUp.ps1') -RunId t1 -Location westeurope -Owner x -DryRun *>&1 | Out-String)
Assert-True ($upDry -match "parameter expiresAt = ''") 'Invoke-AzureUp without -ExpiresAt (the CI) leaves expires to the template'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -Profile nothing -DryRun } 'Profile' 'Start-AzureEnv.ps1 refuses an unknown profile'

Write-Host '== on-demand environment: cost and plan (CLD-046)'
$planDb = Get-EnvPlan -Name dev1 -ProfileName database -Databases 1 -Sku S1 -ExpiresHours 8 -Prices $prices
Write-Host ("       database profile: {0} USD per hour, {1} USD for 8 h" -f $planDb.Cost.PerHourUsd, $planDb.Cost.PeriodUsd)
Assert-True ([math]::Abs($planDb.Cost.PerHourUsd - 0.0403) -lt 0.0005 -and [math]::Abs($planDb.Cost.PeriodUsd - 8 * 0.0403) -lt 0.005) 'database profile: one S1 database costs about 0.04 USD per hour'
$planHost = Get-EnvPlan -Name dev1 -ProfileName hosting -Databases 1 -Sku S1 -ExpiresHours 8 -Prices $prices
Write-Host ("       hosting profile : {0} USD per hour, {1} USD for 8 h" -f $planHost.Cost.PerHourUsd, $planHost.Cost.PeriodUsd)
Assert-True ($planHost.Cost.PerHourUsd -gt $planDb.Cost.PerHourUsd * 3 -and (@($planHost.Cost.Lines | Where-Object { $_.Item -like 'key vault*' }).Count -eq 1)) 'hosting costs more per hour (apps, environment, app database) and counts the Key Vault once'
Assert-True (($planHost.AllDatabases -join ',') -ceq 'db1,app') 'hosting plan: db1 and the app database'
$planText = (Format-EnvPlan -Plan $planDb -Location westeurope) -join "`n"
Assert-True ($planText -match 'ESTIMATED COST' -and $planText -match 'per hour' -and $planText -match 'expires \(UTC\)' -and $planText -match 'purpose=mcptasks-dev') 'the plan shows the cost per hour, the expiry and the tags'
$tg = New-EnvTags $planDb
Assert-True ($tg['env-name'] -ceq 'dev1' -and $tg['created'] -cmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$' -and $tg['env-profile'] -ceq 'database' -and -not $tg.ContainsKey('purpose') -and -not $tg.ContainsKey('owner')) 'extra tags: env-name, created, profile, databases, sku (purpose, owner and expires come from main.bicep)'

Write-Host '== on-demand environment: confirmation (CLD-046)'
Assert-True (-not (Confirm-EnvAction -Prompt 'q' -Reader { 'n' } 6>$null)) 'n does not confirm'
Assert-True (-not (Confirm-EnvAction -Prompt 'q' -Reader { '' } 6>$null)) 'an empty answer does not confirm (default No)'
Assert-True ((Confirm-EnvAction -Prompt 'q' -Reader { 'y' } 6>$null) -and (Confirm-EnvAction -Prompt 'q' -Reader { 'YES' } 6>$null)) 'y and yes confirm'
Assert-True (Confirm-EnvAction -Prompt 'q' -Yes -Reader { throw 'must not ask' } 6>$null) '-Yes confirms without asking'
$startText = Read-Text 'eng/azure/Start-AzureEnv.ps1'
Assert-True ($startText -match "Confirm-EnvAction -Prompt 'Create\? \(y/N\)' -Yes:\`$Yes") 'Start asks Create? (y/N) unless -Yes'
Assert-True ((Read-Text 'eng/azure/Stop-AzureEnv.ps1') -match "Confirm-EnvAction -Prompt 'Delete\? \(y/N\)' -Yes:\`$Yes") 'Stop asks Delete? (y/N) unless -Yes'

Write-Host '== on-demand environment: permissions (CLD-047)'
Assert-True ((Get-PermissionAdvice -Roles @('Contributor') -ProfileName database).Level -eq 'ok') 'database: Contributor is enough'
$ph = Get-PermissionAdvice -Roles @('Contributor') -ProfileName hosting
Assert-True ($ph.Level -eq 'warn' -and $ph.Message -match 'User Access Administrator' -and $ph.Message -match 'Owner') 'hosting: Contributor alone is flagged, the message names the roles'
Assert-True ((Get-PermissionAdvice -Roles @('Owner') -ProfileName hosting).Level -eq 'ok') 'hosting: Owner is enough'
Assert-True ((Get-PermissionAdvice -Roles @('Reader') -ProfileName database).Level -eq 'warn') 'a Reader cannot create'
Assert-True ((Get-PermissionAdvice -Roles @() -ProfileName database).Level -eq 'unknown') 'unreadable roles are reported as unknown, not as refused'
$prov = @(Get-EnvRequiredProviders hosting)
Assert-True (($prov -contains 'Microsoft.KeyVault') -and ($prov -contains 'Microsoft.ManagedIdentity') -and ($prov -contains 'Microsoft.App') -and (@(Get-EnvRequiredProviders database) -notcontains 'Microsoft.KeyVault')) 'hosting needs the Key Vault and managed identity providers; database does not'

Write-Host '== image built in Azure: registry name, cost, build context, templates (CLD-056)'
$rn = Get-RegistryName 'dev-dev1'
Assert-True ($rn -cmatch '^crmt[0-9a-f]{16}$' -and $rn.Length -ge 5 -and $rn.Length -le 50 -and $rn -ceq (Get-RunNames 'dev-dev1').Registry) 'registry name: crmt + 16 hex (lower case letters and digits, 5 to 50 characters, globally unique by hash)'
Assert-True ($rn -cne (Get-RegistryName 'dev-dev2') -and $rn -cne (Get-RegistryName 'dev-dev1').Replace('crmt', 'xxxx') -and (Get-RegistryName ('a' * 24)).Length -eq 20) 'registry name differs per run and has a fixed length'
Assert-True ((Get-EnvImageReference 'crmtabc.azurecr.io' 'dev-dev1') -ceq 'crmtabc.azurecr.io/mcptasks-sample-server:dev-dev1') 'image reference: <login server>/mcptasks-sample-server:<run id>'
Assert-True ($prices.containerRegistry.basicPerDay -eq 0.167) 'prices.json: Basic registry 0.167 USD per day'
$planReg = Get-EnvPlan -Name dev1 -ProfileName hosting -Databases 1 -Sku S1 -ExpiresHours 8 -Prices $prices -Registry
Write-Host ("       hosting with registry: {0} USD per hour, {1} USD for 8 h (without: {2} and {3})" -f $planReg.Cost.PerHourUsd, $planReg.Cost.PeriodUsd, $planHost.Cost.PerHourUsd, $planHost.Cost.PeriodUsd)
Assert-True ([math]::Abs($planReg.Cost.PeriodUsd - $planHost.Cost.PeriodUsd - 0.167) -lt 0.0006) 'the period counts one whole registry day (0.167 USD) for 8 hours'
Assert-True ([math]::Abs($planReg.Cost.PerHourUsd - $planHost.Cost.PerHourUsd - 0.167 / 24) -lt 0.0006) 'the hourly figure counts 1/24 of the registry day'
Assert-True (@($planReg.Cost.Lines | Where-Object { $_.Item -like 'container registry Basic*' }).Count -eq 1 -and @($planHost.Cost.Lines | Where-Object { $_.Item -like 'container registry*' }).Count -eq 0) 'the registry line appears only with the build route'
$regLong = (Get-EnvCost -ProfileName hosting -Databases 1 -Sku S1 -ExpiresHours 48 -Prices $prices -Registry).PeriodUsd - (Get-EnvCost -ProfileName hosting -Databases 1 -Sku S1 -ExpiresHours 48 -Prices $prices).PeriodUsd
Assert-True ([math]::Abs($regLong - 0.334) -lt 0.0006) 'a 48 hour expiry counts two registry days'
Assert-Throws { Get-EnvPlan -Name dev1 -ProfileName database -Databases 1 -Sku S1 -ExpiresHours 8 -Prices $prices -Registry } 'only used by the hosting profile' 'the database profile never has a registry'
Assert-True ((New-EnvTags $planReg)['env-registry'] -ceq 'acr' -and -not (New-EnvTags $planHost).ContainsKey('env-registry')) 'the registry route is tagged so that Show counts it'
$rowReg = Get-EnvRow -Group ([pscustomobject]@{ name = 'rg-mcptasks-dev-dev1'; location = 'canadaeast'; tags = [pscustomobject]@{ 'env-name' = 'dev1'; 'env-profile' = 'hosting'; 'env-databases' = '1'; 'env-sku' = 'S1'; 'env-registry' = 'acr'; created = '2026-12-04T10:00:00Z'; expires = '2026-12-04T18:00:00Z' } }) -Now ([datetime]::Parse('2026-12-04T12:00:00Z', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal)) -Prices $prices
Assert-True ($rowReg.CostSoFarUsd -gt (Get-EnvCostSoFar -ProfileName hosting -Databases 1 -Sku S1 -AgeHours 2 -Prices $prices) + 0.16) 'Show counts the registry in the cost so far'
Assert-True (@(Get-EnvRequiredProviders hosting -Registry) -contains 'Microsoft.ContainerRegistry' -and @(Get-EnvRequiredProviders hosting) -notcontains 'Microsoft.ContainerRegistry') 'the registry provider is required only for the build route'
# The build context: exactly what the Dockerfile copies, no bin, obj, secret or documentation.
$ctxRoot = Join-Path ([IO.Path]::GetTempPath()) ('mcptasks-ctx-test-' + [guid]::NewGuid().ToString('N'))
try {
    [void](New-EnvBuildContext -Destination $ctxRoot -Root $repo)
    $ctxFiles = @(Get-ChildItem -LiteralPath $ctxRoot -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($ctxRoot.Length + 1).Replace('\', '/') })
    Assert-True (($ctxFiles -contains 'samples/McpTasks.Sample.Server/Dockerfile') -and ($ctxFiles -contains 'global.json') -and ($ctxFiles -contains 'Directory.Packages.props') -and ($ctxFiles -contains 'src/Directory.Build.props') -and ($ctxFiles -contains 'README.md')) 'build context holds the Dockerfile and every file it COPYs'
    Assert-True (@($ctxFiles | Where-Object { $_ -match '(^|/)(bin|obj|\.secrets|\.git|local-scripts|docs|TestResults)/' -or $_ -match '(^|/)\.env' -or $_ -match '\.local\.json$' }).Count -eq 0) 'build context holds no bin, obj, .secrets, docs, local scripts or env file'
    $dockerText = Read-Text 'samples/McpTasks.Sample.Server/Dockerfile'
    $copied = @([regex]::Matches($dockerText, '(?m)^COPY\s+(?!--from)(.+?)\s+\S+$') | ForEach-Object { $_.Groups[1].Value -split '\s+' } | Where-Object { $_ })
    $missing = @($copied | Where-Object { -not (Test-Path -LiteralPath (Join-Path $ctxRoot $_)) })
    Assert-True ($copied.Count -ge 8 -and $missing.Count -eq 0) "every COPY source of the Dockerfile exists in the build context (missing: $($missing -join ', '))"
}
finally { if (Test-Path -LiteralPath $ctxRoot) { Remove-Item -LiteralPath $ctxRoot -Recurse -Force } }
Assert-True (Test-BuildContextSkipFile '.env.local' -and Test-BuildContextSkipFile 'x.local.json' -and -not (Test-BuildContextSkipFile 'appsettings.json')) 'secret-like file names are never uploaded'
$crb = Read-Text 'deploy/azure/modules/container-registry.bicep'
Assert-True ($crb -match "name: 'Basic'" -and $crb -match 'adminUserEnabled: false' -and $crb -notmatch 'adminUserEnabled: true' -and $crb -notmatch 'anonymousPullEnabled: true') 'registry: Basic SKU, admin user disabled, no anonymous pull'
$rpb = Read-Text 'deploy/azure/modules/registry-pull.bicep'
Assert-True ($rpb -match '7f951dda-4ed3-4680-a7ca-43fe172d538d' -and $rpb -match 'scope: registry' -and $rpb -match "principalType: 'ServicePrincipal'") 'AcrPull (built-in role) for the identity, at the scope of the registry'
Assert-True ($ca -match '(?m)^var registries = empty\(registryServer\)' -and $ca -match 'identity: identityResourceId' -and ([regex]::Matches($ca, '(?m)^\s+registries: registries\s*$')).Count -eq 2 -and $ca -notmatch 'passwordSecretRef' -and $ca -notmatch 'username:') 'the app and the job pull with the identity (registries with identity, no password)'
Assert-True ($main -match 'param deployRegistry bool = false' -and $main -match "module registry 'modules/container-registry\.bicep' = if \(deployRegistry\)" -and $main -match "module registryPull 'modules/registry-pull\.bicep' = if \(deployHosting && deployRegistry\)" -and $main -match 'output registryLoginServer string') 'main.bicep: the registry is off by default, created with the server, pulled by the identity (CLD-056)'
$upText = Read-Text 'eng/azure/Invoke-AzureUp.ps1'
Assert-True ($upText -match '\[switch\]\$CreateRegistry' -and $upText -match 'deployRegistry\s+= @\{ value = \[bool\]\$CreateRegistry \}') 'Invoke-AzureUp: the registry is a switch that the CI never passes'
Assert-True ((Read-Text '.github/workflows/azure.yml') -notmatch 'CreateRegistry' -and (Read-Text '.github/workflows/azure.yml') -notmatch 'acr build') 'the CI workflow does not use the registry route'

Write-Host '== leftover deployment record (CLD-057)'
$recGood = [pscustomobject]@{ name = 'mcptasks-dev-dev1'; location = 'westeurope'; runId = 'dev-dev1'; purpose = 'mcptasks-dev' }
$recCi = [pscustomobject]@{ name = 'mcptasks-dev-dev1'; location = 'westeurope'; runId = 'dev-dev1'; purpose = 'mcptasks-ci' }
$recOther = [pscustomobject]@{ name = 'mcptasks-dev-dev1'; location = 'westeurope'; runId = 'something-else'; purpose = 'mcptasks-dev' }
$recBlank = [pscustomobject]@{ name = 'mcptasks-dev-dev1'; location = 'westeurope'; runId = $null; purpose = $null }
Assert-True ((Get-DeploymentRecordAction -Record $null -RunId 'dev-dev1').Action -eq 'none') 'no record: nothing to do'
$ra = Get-DeploymentRecordAction -Record $recGood -RunId 'dev-dev1'
Assert-True ($ra.Action -eq 'delete' -and $ra.Message -match 'westeurope' -and $ra.Message -match 'mcptasks-dev-dev1') 'a record of this developer environment (any location) is deleted first, the message names the location'
Assert-True ((Get-DeploymentRecordAction -Record $recCi -RunId 'dev-dev1').Action -eq 'refuse') 'a record with another purpose is refused, never deleted'
$rr = Get-DeploymentRecordAction -Record $recOther -RunId 'dev-dev1'
Assert-True ($rr.Action -eq 'refuse' -and $rr.Message -match 'az deployment sub delete --name mcptasks-dev-dev1' -and $rr.Message -match 'another environment name|another name|use another') 'a record of another run is refused with the manual command'
Assert-True ((Get-DeploymentRecordAction -Record $recBlank -RunId 'dev-dev1').Action -eq 'refuse') 'a record whose parameters cannot be read is refused'
Assert-True ((Get-DeploymentRecordAction -Record ([pscustomobject]@{ name = 'mcptasks-dev-dev2'; location = 'x'; runId = 'dev-dev1'; purpose = 'mcptasks-dev' }) -RunId 'dev-dev1').Action -eq 'refuse') 'a record with another name is refused'
$leftRec = Get-CleanVerdict -GroupExists $false -DeploymentRecord 'mcptasks-dev-dev1'
Assert-True (-not $leftRec.Clean -and ($leftRec.Leftovers -join '|') -match 'az deployment sub delete --name mcptasks-dev-dev1') 'a leftover deployment record is not clean and says how to delete it'
Assert-True ((Get-CleanVerdict -GroupExists $false -DeploymentRecord '').Clean) 'no record is clean'
$cleanText = Read-Text 'eng/azure/Test-AzureClean.ps1'
Assert-True ($cleanText -match 'Get-DeploymentRecord \$RunId' -and $cleanText -match '-DeploymentRecord \$record') 'Test-AzureClean looks for the run''s deployment record'
$downText = Read-Text 'eng/azure/Invoke-AzureDown.ps1'
Assert-True ($downText -match '(?s)Clear-DeletedVaults.*Remove-DeploymentRecord -RunId \$RunId' -and $downText -match 'Remove-DeploymentRecord -RunId \$RunId -DryRun') 'Invoke-AzureDown deletes the record after the group is gone (and prints it in a dry run)'
$commonText = Read-Text 'eng/azure/AzureCommon.ps1'
Assert-True ($commonText -match "'deployment', 'sub', 'delete', '--name'" -and $commonText -match 'AllowFailure -Arguments \$azArgs' -and $commonText -match "properties\.parameters\.purpose\.value\}'") 'the record is deleted with az deployment sub delete; a missing record is not an error; the check reads only name, location and two parameters, never the outputs (the SQL password)'
Assert-True ($startText -match 'Get-DeploymentRecordAction' -and $startText -match "Action -eq 'refuse'" -and $startText -match 'Remove-DeploymentRecord -RunId \$runId') 'Start refuses a foreign record and deletes a leftover record of the same environment'

Write-Host '== role assignee of the permission check (CLD-058)'
$graphOk = '{"id":"00000000-0000-0000-0000-000000000001","userPrincipalName":"me@example.invalid"}'
$c1 = @(Get-RoleAssigneeCandidates -UserType 'user' -UserName 'me@example.invalid' -GraphJson $graphOk)
Assert-True ($c1.Count -eq 2 -and $c1[0] -ceq '00000000-0000-0000-0000-000000000001' -and $c1[1] -ceq 'me@example.invalid') 'a user: the object id first, then the user principal name (no duplicate of the account name)'
$c2 = @(Get-RoleAssigneeCandidates -UserType 'user' -UserName 'me@example.invalid' -GraphJson '')
Assert-True ($c2.Count -eq 1 -and $c2[0] -ceq 'me@example.invalid') 'Graph unreachable (empty answer): the account name from az account show is the fallback'
$c3 = @(Get-RoleAssigneeCandidates -UserType 'user' -UserName 'me@example.invalid' -GraphJson 'not json {')
Assert-True ($c3.Count -eq 1 -and $c3[0] -ceq 'me@example.invalid') 'an unparsable Graph answer is ignored quietly'
$c4 = @(Get-RoleAssigneeCandidates -UserType 'servicePrincipal' -UserName '11111111-1111-1111-1111-111111111111' -GraphJson $graphOk)
Assert-True ($c4.Count -eq 1 -and $c4[0] -ceq '11111111-1111-1111-1111-111111111111') 'a service principal sign-in: its application id from az account show, Graph is not used'
$c5 = @(Get-RoleAssigneeCandidates -UserType 'user' -UserName 'guest_x#EXT#@example.invalid' -GraphJson '{"id":"","userPrincipalName":"guest@example.invalid"}')
Assert-True ($c5.Count -eq 2 -and $c5[0] -ceq 'guest@example.invalid') 'an empty id is skipped'
Assert-True (@(Get-RoleAssigneeCandidates -UserType 'user' -UserName '' -GraphJson '').Count -eq 0) 'nothing known: no candidate (the check then reports unknown, never refused)'
$envText = Read-Text 'eng/azure/AzureEnvCommon.ps1'
Assert-True ($envText -notmatch "'--assignee', \`$account\.User" -and $envText -match "'signed-in-user', 'show'") 'the permission check does not pass the account name as the only assignee'

Write-Host '== on-demand environment: dry run lists the az commands and no secret (CLD-046)'
function global:az { throw 'az must not be called in a dry run' }
$dryDb = (& $startScript -Name dev1 -Location westeurope -DryRun *>&1 | Out-String)
$dryHost = (& $startScript -Name dev1 -Location westeurope -Profile hosting -Databases 2 -DryRun *>&1 | Out-String)
$dryExt = (& $startScript -Name dev1 -Location westeurope -Profile hosting -Image 'ghcr.io/example/img:1' -DryRun *>&1 | Out-String)
$dryStop = (& (Join-Path $PSScriptRoot 'Stop-AzureEnv.ps1') -Name dev1 -DryRun *>&1 | Out-String)
$dryStopAll = (& (Join-Path $PSScriptRoot 'Stop-AzureEnv.ps1') -All -DryRun *>&1 | Out-String)
$dryShow = (& (Join-Path $PSScriptRoot 'Show-AzureEnv.ps1') -DryRun *>&1 | Out-String)
Remove-Item -Path 'Function:/az' -ErrorAction SilentlyContinue
foreach ($o in $dryDb, $dryHost, $dryExt, $dryStop, $dryStopAll, $dryShow) { Assert-True ($o -notmatch 'must not be called') 'dry run calls no az command' }
Assert-True ($dryDb -match 'az account show' -and $dryDb -match 'az bicep version' -and $dryDb -match 'provider show --namespace Microsoft\.Sql' -and $dryDb -match 'az group exists') 'dry run (database): prerequisite commands'
Assert-True ($dryDb -match 'az deployment sub create --name mcptasks-dev-dev1' -and $dryDb -match 'firewall-rule create' -and $dryDb -match 'az deployment group create') 'dry run (database): group and server, firewall rule, databases'
Assert-True ($dryDb -notmatch 'containerapp' -and $dryDb -notmatch 'Microsoft\.KeyVault') 'dry run (database): no hosting, no Key Vault'
Assert-True ($dryHost -match 'Microsoft\.KeyVault' -and $dryHost -match 'Microsoft\.ManagedIdentity' -and $dryHost -match 'containerapp job start' -and $dryHost -match 'health/ready') 'dry run (hosting): providers, migrate job, readiness'
Assert-True ($dryDb -match 'ESTIMATED COST' -and $dryDb -match 'USD per hour' -and $dryHost -match 'USD per hour') 'dry run shows the estimated cost per hour'
Assert-True ($dryDb -match 'no confirmation asked' -and $dryDb -notmatch 'Create\? \(y/N\)') 'a dry run does not ask'
$regName = (Get-RunNames 'dev-dev1').Registry
$dryHostFlat = $dryHost -replace '\s+', ' '   # the console wraps long lines
Assert-True ($dryHostFlat -match "container registry $regName" -and $dryHostFlat -match 'az acr build --registry crmt[0-9a-f]{16} --image mcptasks-sample-server:dev-dev1 --file samples/McpTasks\.Sample\.Server/Dockerfile' -and $dryHostFlat -match 'role AcrPull' -and $dryHostFlat -match 'Microsoft\.ContainerRegistry') 'dry run (hosting, no -Image): registry, az acr build, AcrPull and the provider'
$posBuild = $dryHost.IndexOf('[dry-run] az acr build --registry'); $posHosting = $dryHost.IndexOf('== 4. hosting'); $posFirst = $dryHost.IndexOf('== 1. resource group'); $posMigrate = $dryHost.IndexOf('== 5. migrate')
Assert-True ($posFirst -ge 0 -and $posFirst -lt $posBuild -and $posBuild -lt $posHosting -and $posHosting -lt $posMigrate) 'the build comes after the first deployment (registry exists) and before the hosting deployment'
Assert-True ($dryHost -match 'container registry Basic' -and $dryHost -match 'USD per hour') 'the plan shows the registry cost'
Assert-True ($dryExt -notmatch 'az acr build' -and $dryExt -notmatch 'Microsoft\.ContainerRegistry' -and $dryExt -notmatch 'container registry Basic' -and $dryExt -match 'external image' -and $dryExt -match 'ghcr\.io/example/img:1') 'dry run with -Image: no registry, no build, no registry provider, no registry cost'
Assert-True ($dryDb -notmatch 'acr build' -and $dryDb -notmatch 'registry' ) 'dry run (database): no registry'
Assert-True ($dryHost -match 'az ad signed-in-user show' -and $dryHost -match 'az role assignment list --assignee <your object id>') 'dry run: the permission check asks for the object id of the signed-in user'
Assert-True ($dryHost -match 'az deployment sub show --name mcptasks-dev-dev1' -and $dryHost -match 'leftover deployment record') 'dry run: Start looks for a leftover deployment record'
foreach ($o in $dryDb, $dryHost, $dryExt, $dryStop) {
    Assert-True ($o -notmatch 'Password=' -and $o -notmatch 'adminPassword' -and $o -notmatch '(?i)connectionString\s*[:=]\s*\S' -and $o -notmatch '[A-Za-z0-9]{32}') 'dry run output holds no password or connection string'
}
Assert-True ($dryDb -match 'Get-Content -Raw -LiteralPath' -and $dryDb -match '\.databases\[0\]\.connectionString' -and $dryDb -match 'Stop-AzureEnv\.ps1 -Name dev1') 'the end of Start prints the load line that READS the file, and the Stop command'
Assert-True ($dryStop -match 'az group delete --name rg-mcptasks-dev-dev1' -and $dryStop -match 'az keyvault purge' -and $dryStop -match 'az keyvault list-deleted' -and $dryStop -match 'az group list --tag run-id=dev-dev1') 'dry run of Stop: delete the group, purge the vault, verify with the deleted-vault list and the tag list'
Assert-True ($dryStop -match 'az deployment sub delete --name mcptasks-dev-dev1' -and $dryStop -match 'deployment record') 'dry run of Stop: the subscription deployment record is deleted (CLD-057)'
$env:MCPTASKS_AZURE_LOCATION = $savedLoc

Write-Host '== on-demand environment: secrets file (CLD-048)'
$tmpRoot = Join-Path ([IO.Path]::GetTempPath()) ('mcptasks-env-test-' + [guid]::NewGuid().ToString('N'))
try {
    $sp = Get-EnvSecretsPath -Name dev1 -Root $tmpRoot
    Assert-True ($sp -ceq (Join-Path (Join-Path $tmpRoot '.secrets') 'azure-env-dev1.json')) 'the file is <root>/.secrets/azure-env-<name>.json'
    $defaultPath = Get-EnvSecretsPath -Name dev1
    Assert-True ($defaultPath.StartsWith($repo) -and $defaultPath -match '[\\/]\.secrets[\\/]azure-env-dev1\.json$') 'by default the file is under .secrets/ at the repository root'
    Assert-True ((Read-Text '.gitignore') -match '(?m)^/\.secrets/\s*$') '.secrets/ is gitignored'
    Assert-Throws { Get-EnvSecretsPath -Name '../evil' -Root $tmpRoot } 'Invalid environment name' 'a name cannot escape the folder'
    $testPassword = 'Zz9' + (New-SqlAdminPassword).Substring(3)
    $fqdn = 'sql-mcptasks-dev-dev1.example.invalid'
    $cs = New-EnvConnectionString $fqdn 'db1' 'mcptasksadmin' $testPassword
    $doc = [ordered]@{ environment = 'dev1'; server = $fqdn; adminPassword = $testPassword; databases = @([ordered]@{ name = 'db1'; connectionString = $cs }) }
    $console = (& { $how = Save-EnvSecrets -Path $sp -Document $doc; Write-Host "saved: $how"; Get-EnvLoadCommands -Path $sp -Count 1 } *>&1 | Out-String)
    Assert-True (Test-Path -LiteralPath $sp) 'the file is written'
    Assert-True ($console -notmatch [regex]::Escape($testPassword) -and $console -notmatch 'Password=') 'the console output of saving and of the load line holds neither the password nor a connection string'
    Assert-True ((Get-Content -Raw -LiteralPath $sp | ConvertFrom-Json).databases[0].connectionString -ceq $cs) 'the load line reads back the connection string of database 1'
    $loadLine = (Get-EnvLoadCommands -Path $sp -Count 2)
    Assert-True ($loadLine.Count -eq 2 -and $loadLine[1] -match '\.databases\[1\]') 'one load line per database'
    if ($env:OS -eq 'Windows_NT') {
        $acl = Get-Acl -LiteralPath $sp
        Assert-True (@($acl.Access).Count -eq 1 -and $acl.AreAccessRulesProtected) 'Windows: the file has one access rule (you) and no inheritance'
    }
    Assert-True (@(Get-LocalEnvNames -Root $tmpRoot) -contains 'dev1') 'local environments are listed by file name only'
}
finally { if (Test-Path -LiteralPath $tmpRoot) { Remove-Item -LiteralPath $tmpRoot -Recurse -Force } }
Assert-True ($startText -notmatch 'Write-Host[^\r\n]*\$password' -and $startText -notmatch 'Write-Host[^\r\n]*\$doc\b' -and $startText -notmatch 'Write-Output[^\r\n]*\$password') 'Start never writes the password or the document to the console'
Assert-True ($startText -match 'Restore-EnvVars' -and $startText -match 'MCPTASKS_SQL_ADMIN_PASSWORD') 'Start puts the password in the process environment only for the CI scripts and restores the caller''s values'
$ev = 'MCPTASKS_TEST_ENV_VAR_X'
[Environment]::SetEnvironmentVariable($ev, 'before', 'Process')
$sv = Save-EnvVars @($ev)
[Environment]::SetEnvironmentVariable($ev, 'changed', 'Process')
Restore-EnvVars $sv
Assert-True ([Environment]::GetEnvironmentVariable($ev, 'Process') -ceq 'before') 'saved environment variables are restored'
[Environment]::SetEnvironmentVariable($ev, $null, 'Process')

Write-Host '== on-demand environment: Stop only deletes your dev groups (CLD-050)'
$groupsFixture = @'
[
 {"name":"rg-mcptasks-dev-dev1","tags":{"purpose":"mcptasks-dev","env-name":"dev1","owner":"me@example.invalid","run-id":"dev-dev1"}},
 {"name":"rg-mcptasks-dev-dev2","tags":{"purpose":"mcptasks-dev","env-name":"dev2","owner":"other@example.invalid"}},
 {"name":"rg-mcptasks-123-1","tags":{"purpose":"mcptasks-ci","run-id":"123-1","owner":"me@example.invalid"}},
 {"name":"rg-mcptasks-dev-dev3","tags":{"purpose":"mcptasks-ci","env-name":"dev3","owner":"me@example.invalid"}},
 {"name":"rg-mcptasks-dev-dev4"},
 {"name":"rg-production","tags":{"purpose":"mcptasks-dev","env-name":"dev5","owner":"me@example.invalid"}},
 {"name":"rg-mcptasks-dev-dev6","tags":{"purpose":"mcptasks-dev","env-name":"dev7","owner":"me@example.invalid"}}
]
'@ | ConvertFrom-Json
$own = @(Get-OwnedDevGroups -Groups $groupsFixture -Owner 'ME@example.invalid')
Assert-True ($own.Count -eq 1 -and $own[0].name -ceq 'rg-mcptasks-dev-dev1') '-All: only dev groups of the signed-in owner (case-insensitive owner, group name matching env-name)'
Assert-True (@(Get-OwnedDevGroups -Groups $groupsFixture -Owner '').Count -eq 0) '-All: without a known owner nothing is selected'
Assert-True (@(Get-OwnedDevGroups -Groups @($null) -Owner 'me@example.invalid').Count -eq 0) '-All: nothing in, nothing out'
Assert-DevGroupDeletable -Group $groupsFixture[0] -Name dev1 -Owner 'me@example.invalid'
Assert-True $true 'the named dev group of the owner may be deleted'
Assert-Throws { Assert-DevGroupDeletable -Group $groupsFixture[2] -Name 123-1 -Owner 'me@example.invalid' } 'Refusing' 'a CI group is refused'
Assert-Throws { Assert-DevGroupDeletable -Group $groupsFixture[3] -Name dev3 -Owner 'me@example.invalid' } 'does not carry the tag purpose=mcptasks-dev' 'a dev-named group tagged as CI is refused'
Assert-Throws { Assert-DevGroupDeletable -Group $groupsFixture[4] -Name dev4 -Owner 'me@example.invalid' } 'does not carry the tag' 'an untagged group is refused'
Assert-Throws { Assert-DevGroupDeletable -Group $groupsFixture[1] -Name dev2 -Owner 'me@example.invalid' } 'another owner' 'a group of another owner is refused'
Assert-Throws { Assert-DevGroupDeletable -Group $groupsFixture[0] -Name dev2 -Owner 'me@example.invalid' } 'Refusing' 'a group that is not the named one is refused'
Assert-Throws { Assert-DevGroupDeletable -Group $groupsFixture[6] -Name dev6 -Owner 'me@example.invalid' } 'env-name' 'a group whose env-name tag disagrees is refused'
$stopText = Read-Text 'eng/azure/Stop-AzureEnv.ps1'
Assert-True ($stopText -match 'Get-OwnedDevGroups' -and $stopText -match 'Assert-DevGroupDeletable' -and $stopText -match 'Invoke-AzureDown\.ps1') 'Stop uses the owner filter, the tag guard and the CI teardown script'
Assert-True ($stopText -notmatch "'group', 'delete'") 'Stop never calls az group delete itself: only the guarded teardown script does'

Write-Host '== on-demand environment: Show (CLD-051)'
$nowShow = [datetime]::Parse('2026-12-10T12:00:00Z', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal)
$old = '{"name":"rg-mcptasks-dev-x","location":"westeurope","tags":{"purpose":"mcptasks-dev","env-name":"x","created":"2026-12-09T06:00:00Z","expires":"2026-12-10T09:00:00Z","env-profile":"hosting","env-databases":"2","env-sku":"S1","owner":"o"}}' | ConvertFrom-Json
$row = Get-EnvRow -Group $old -Now $nowShow -Prices $prices
Assert-True ($row.AgeHours -eq 30 -and $row.CostSoFarUsd -gt 1 -and (($row.Warnings -join ' ') -match 'PAST EXPIRY by 3 h') -and (($row.Warnings -join ' ') -match 'more than 24 h')) 'an environment past expiry and older than 24 h gets both warnings and a cost so far'
$young = '{"name":"rg-mcptasks-dev-y","location":"westeurope","tags":{"purpose":"mcptasks-dev","env-name":"y","created":"2026-12-10T10:00:00Z","expires":"2026-12-10T18:00:00Z","env-profile":"database","env-databases":"1","env-sku":"S1","owner":"o"}}' | ConvertFrom-Json
$rowY = Get-EnvRow -Group $young -Now $nowShow -Prices $prices
Assert-True ($rowY.Warnings.Count -eq 0 -and [math]::Abs($rowY.CostSoFarUsd - 0.0806) -lt 0.001) 'a young environment has no warning; two started hours of one S1 database'
$odd = '{"name":"rg-mcptasks-dev-z","tags":{"purpose":"mcptasks-dev","env-name":"z","owner":"o"}}' | ConvertFrom-Json
$rowZ = Get-EnvRow -Group $odd -Now $nowShow -Prices $prices
Assert-True ($null -eq $rowZ.CostSoFarUsd -and ($rowZ.Warnings -join ' ') -match 'no readable expires') 'missing tags do not break Show'
$showText = Read-Text 'eng/azure/Show-AzureEnv.ps1'
Assert-True ($showText -notmatch "'delete'" -and $showText -notmatch 'Remove-Item') 'Show only reads and never deletes (an expired environment is reported, not removed)'

Write-Host '== sweeper: developer environments with a grace period (CLD-052)'
$nowSw = [datetime]::Parse('2026-12-02T12:00:00Z', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal)
$swFix = @'
[
 {"name":"rg-mcptasks-dev-a","tags":{"purpose":"mcptasks-dev","expires":"2026-12-02T05:00:00Z"}},
 {"name":"rg-mcptasks-dev-b","tags":{"purpose":"mcptasks-dev","expires":"2026-12-01T23:00:00Z"}},
 {"name":"rg-mcptasks-dev-c","tags":{"purpose":"mcptasks-dev","expires":"later"}},
 {"name":"rg-mcptasks-ci1","tags":{"purpose":"mcptasks-ci","expires":"2026-12-02T11:59:00Z"}},
 {"name":"rg-other","tags":{"purpose":"mcptasks-prod","expires":"2020-01-01T00:00:00Z"}}
]
'@ | ConvertFrom-Json
$swSkipped = $null
$swExp = @(Get-ExpiredGroups -Groups $swFix -Now $nowSw -Skipped ([ref]$swSkipped))
Assert-True ($swExp.Count -eq 2 -and ($swExp.Name -contains 'rg-mcptasks-dev-b') -and ($swExp.Name -contains 'rg-mcptasks-ci1')) 'a dev group is swept only after the 12 h grace period; a CI group right after its expiry'
Assert-True (($swExp | Where-Object Name -eq 'rg-mcptasks-dev-b').Purpose -ceq 'mcptasks-dev' -and @($swSkipped).Count -eq 1) 'the purpose is reported; an unparsable dev expiry is reported, not deleted'
Assert-True (@(Get-ExpiredGroups -Groups $swFix -Now $nowSw -DevGrace 24).Name -notcontains 'rg-mcptasks-dev-b') 'the grace period is a parameter'
$devVault = '[{"name":"kv-mt-0123456789abcdef","properties":{"location":"westeurope","tags":{"purpose":"mcptasks-dev"}}}]' | ConvertFrom-Json
Assert-True (@(Get-SweepableDeletedVaults -Deleted $devVault).Count -eq 1) 'the sweeper also purges the soft-deleted vault of a dev environment'
$upText = Read-Text 'eng/azure/Invoke-AzureUp.ps1'
Assert-True ($upText -match "\[string\]\`$Purpose = 'mcptasks-ci'" -and $upText -match '\$maxHours = if \(\$Purpose -eq ''mcptasks-dev''\) \{ 168 \} else \{ 6 \}') 'Invoke-AzureUp keeps the CI defaults (purpose ci, 1 to 6 hours) and allows 168 hours only for a dev environment'
Assert-True ((Read-Text '.github/workflows/azure.yml') -notmatch 'Purpose|mcptasks-dev') 'the CI workflow does not use the developer environment'
Assert-True ($settext -match 'On-demand environment \(for developers\)' -and $settext -match 'Start-AzureEnv\.ps1' -and $settext -match 'Stop-AzureEnv\.ps1' -and $settext -match 'grace period' -and $settext -match 'same subscription') 'SETUP.md has the section for developers, names both commands and the sweeper conditions (CLD-049)'

Write-Host '== SETUP.md and documents drift guard (CLD-053)'
. (Join-Path $PSScriptRoot 'Test-SetupDocs.ps1')
$fxSetup = "## 1. One`n## 2. Two`nSee section 2. CLD-001."
$pathProblems = @(Test-PathsExist 'See deploy/azure/main.bicep, eng/azure/NoSuchScript.ps1, deploy/azure/** and Start-AzureEnv.ps1.' $repo) -join '|'
Assert-True ($pathProblems -match 'NoSuchScript' -and $pathProblems -notmatch 'main\.bicep' -and $pathProblems -notmatch 'Start-AzureEnv') 'guard (1): a missing path or script fails; existing ones and globs do not'
$fxSpec = "| CLD-001 | x | y | z |`n| CLD-002 | x | y | z |"
Assert-True (@(Test-RequirementIds 'CLD-001 and CLD-002' $fxSpec).Count -eq 0 -and (@(Test-RequirementIds 'CLD-001 CLD-999' $fxSpec) -join '|') -match 'CLD-999') 'guard (2): a requirement ID that the spec lacks fails'
$fxBicep = @("resource a 'Microsoft.Sql/servers@2023-01-01' = {}", "resource g 'Microsoft.Resources/resourceGroups@2024-03-01' = {}")
$fxInit = "foreach (`$ns in 'Microsoft.Sql') {`n}"
$fxProv = "<!-- drift:providers:start -->`nMicrosoft.Sql`n<!-- drift:providers:end -->`nBuilt in: Microsoft.Resources."
Assert-True (@(Test-ProviderList $fxProv $fxBicep $fxInit).Count -eq 0) 'guard (3): a provider list with every namespace of the templates passes'
Assert-True ((@(Test-ProviderList $fxProv.Replace('Microsoft.Sql', 'Microsoft.Foo') $fxBicep $fxInit) -join '|') -match 'lacks Microsoft\.Sql') 'guard (3): a namespace of a template that the list lacks fails'
Assert-True ((@(Test-ProviderList $fxProv $fxBicep "foreach (`$ns in 'Microsoft.Sql', 'Microsoft.App') {`n}") -join '|') -match 'lacks the provider Microsoft\.App') 'guard (3): a provider the bootstrap registers and the list lacks fails'
Assert-True ((@(Test-ProviderList $fxProv.Replace('Built in: Microsoft.Resources.', '') $fxBicep $fxInit) -join '|') -match 'built-in provider Microsoft\.Resources') 'guard (3): a built-in namespace must still be named'
Assert-True (@(Test-SectionNumbers $fxSetup @{}).Count -eq 0 -and (@(Test-SectionNumbers ($fxSetup + ' Sections 1 to 3.') @{}) -join '|') -match 'no section 3' -and (@(Test-SectionNumbers $fxSetup @{ 'x.md' = 'see SETUP.md section 9' }) -join '|') -match 'x\.md cites SETUP\.md section 9') 'guard (4): a section number that does not exist fails, here and in other files'
Assert-True (@(Test-NoLocalDocsFolder @{ 'a.md' = 'see docs/specs/cloud.md and docs/templates.md' }).Count -eq 0) 'guard (5): other paths under docs pass'
$localHits = @(Test-NoLocalDocsFolder @{ 'a.md' = "x`nplan: docs/tmp/x.md"; 'b.md' = 'see `docs\tmp\y`'; 'c.md' = 'under docs/tmp.' }) -join '|'
Assert-True ($localHits -match 'a\.md line 2' -and $localHits -match 'b\.md line 1' -and $localHits -match 'c\.md line 1') 'guard (5): a document that mentions the unchecked-in folder fails, with either separator'
# The walk, on a made-up tree: folders that are not checked in are not entered.
$docRoot = Join-Path ([IO.Path]::GetTempPath()) ('mcptasks-docs-test-' + [guid]::NewGuid().ToString('N'))
try {
    foreach ($rel in 'README.md', 'docs/a.md', 'docs/tmp/b.md', '.claude/c.md', 'local-scripts/d.md', 'x/artifacts/e.md', 'x/bin/f.md', 'x/obj/g.md', 'x/node_modules/h.md', 'docs/note.txt') {
        $full = Join-Path $docRoot $rel
        New-Item -ItemType Directory -Path (Split-Path $full -Parent) -Force | Out-Null
        [IO.File]::WriteAllText($full, 'x')
    }
    $walked = @(Get-RepoDocuments $docRoot) -join ','
    Assert-True ($walked -ceq '.claude/c.md,docs/a.md,README.md') "guard (5): the document walk skips folders that are not checked in ($walked)"
}
finally { if (Test-Path -LiteralPath $docRoot) { Remove-Item -LiteralPath $docRoot -Recurse -Force } }
$setupProblems = @(Get-SetupDocProblems $repo)
$setupProblems | ForEach-Object { Write-Host "       $_" }
Assert-True ($setupProblems.Count -eq 0) 'SETUP.md and the documents agree with the scripts, templates and the spec (the real repository)'
Assert-True ($settext.Contains('0.0403') -and $settext.Contains('0.1886')) 'SETUP.md quotes the current hourly cost estimates of a developer environment'
Assert-True ($settext.Contains('0.1956') -and $settext.Contains('1.7084') -and $settext.Contains('0.167') -and $settext -match 'az acr build' -and $settext -match 'InvalidDeploymentLocation' -and $settext -match 'az deployment sub delete --name mcptasks-dev-' -and $settext -match 'TasksOperationsNotAllowed' -and $settext -match 'Checklist of the build route') 'SETUP.md quotes the registry numbers, the build route, its two known errors and the checklist of the build route (CLD-056 to CLD-058)'
Assert-True ((Read-Text '.github/workflows/pr.yml') -match 'Test-SetupDocs\.ps1' -and (Read-Text '.github/workflows/pr.yml') -match '(?s)script-self-tests:.*Test-SetupDocs\.ps1.*secret-scan:') 'pr.yml runs the drift guard in the job script-self-tests'

Write-Host '== runtime board with the environment (CLD-060 to CLD-063)'
$boardFiles = 'AzureEnvCommon.ps1', 'Start-AzureEnv.ps1', 'Stop-AzureEnv.ps1', 'Show-AzureEnv.ps1', 'Show-AzureBoard.ps1'
foreach ($bf in $boardFiles) {
    $errs = $null; $toks = $null
    [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $bf), [ref]$toks, [ref]$errs)
    Assert-True (@($errs).Count -eq 0) "$bf parses without errors in this PowerShell ($($PSVersionTable.PSVersion))"
}
function global:az { throw 'az must not be called in a dry run' }
$boardDry = (& $startScript -Name dev1 -Profile hosting -Databases 1 -Sku S1 -Location canadaeast -WithBoard -DryRun *>&1 | Out-String)
$boardShowDry = (& (Join-Path $PSScriptRoot 'Show-AzureBoard.ps1') -Name dev1 -DryRun *>&1 | Out-String)
$boardStopDry = (& (Join-Path $PSScriptRoot 'Show-AzureBoard.ps1') -Name dev1 -Stop -DryRun *>&1 | Out-String)
$envStopDry = (& (Join-Path $PSScriptRoot 'Stop-AzureEnv.ps1') -Name dev1 -DryRun *>&1 | Out-String)
Remove-Item -Path 'Function:/az' -ErrorAction SilentlyContinue
Assert-True ($boardDry -notmatch 'must not be called' -and $boardShowDry -notmatch 'must not be called') 'board dry runs call no az command'
Assert-True ($boardDry -match '== 7\. runtime board' -and $boardDry -match 'board-readonly-login\.sql' -and $boardDry -match 'api/snapshot' -and $boardDry -match '127\.0\.0\.1:18090') 'Start -WithBoard dry run prints the board steps (login script, snapshot check, 127.0.0.1:18090)'
Assert-True ($boardDry -match 'runtime board\s+: a local process' -and $boardDry -match 'cost estimate above does not change') 'the plan says the board is local and the cost estimate does not change'
Assert-True ($boardDry -match 'never printed' -and $boardDry -notmatch '(?i)password=' -and $boardShowDry -notmatch '(?i)password=') 'the board dry runs show no password'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -WithBoard -DryRun } 'needs -Profile hosting' 'Start -WithBoard is refused for the database profile'
Assert-True ($boardShowDry -match 'refuse when the board of dev1 already runs' -and $boardShowDry -match 'refuse when port 18090 is in use') 'Show-AzureBoard dry run names its refusals'
Assert-True ($boardStopDry -match 'would be stopped') 'Show-AzureBoard -Stop dry run'
Assert-True ($envStopDry -match 'stopped FIRST' -and $envStopDry -match 'a running board of dev1 would be stopped first') 'Stop dry run lists the board'
$stopText = Read-Text 'eng/azure/Stop-AzureEnv.ps1'
Assert-True ($stopText.IndexOf('Stop-EnvBoard -Name') -gt 0 -and $stopText.IndexOf('Stop-EnvBoard -Name') -lt $stopText.IndexOf('Invoke-AzureDown.ps1" -RunId')) 'Stop-AzureEnv stops the board BEFORE Invoke-AzureDown'
$startText = Read-Text 'eng/azure/Start-AzureEnv.ps1'
Assert-True ($startText -match '(?s)WithBoard.*Initialize-EnvBoardSecret.*Start-EnvBoard' -and $startText -notmatch 'BOARD_PASSWORD' -and $startText -notmatch 'sqlcmd') 'Start only calls the shared functions (no password handling, no sqlcmd) for the board'
$commonText = Read-Text 'eng/azure/AzureEnvCommon.ps1'
Assert-True ($commonText -match "ArgumentList @\('runtime-board\.dll'\)" -and $commonText -notmatch '-v BOARD_PASSWORD') 'the board is started without secrets on its command line'
Assert-True ($commonText -match "'MCPTASKS_BOARD_BIND', '127\.0\.0\.1'" -and $commonText -match 'Restore-EnvVars \$saved') 'the board binds 127.0.0.1 and the caller environment is restored'
Assert-Throws { & (Join-Path $PSScriptRoot 'Show-AzureBoard.ps1') -Name zz-no-such-env *>&1 | Out-Null; if ($LASTEXITCODE -ne 0) { throw 'exit nonzero' } } 'exit nonzero' 'Show-AzureBoard exits 1 for an environment without a secrets file'
# The script runner of the login script.
Assert-True ((Split-SqlBatches "A;`nGO`nB;`r`n  go  `r`n`r`nGO`nC;").Count -eq 3) 'Split-SqlBatches splits on GO lines and drops empty batches'
Assert-True ((Split-SqlBatches 'SELECT 1; -- no separator').Count -eq 1) 'a script without GO is one batch'
Assert-True ((Expand-SqlcmdVariables 'x = N''$(BOARD_PASSWORD)'';' @{ BOARD_PASSWORD = 'abc123' }) -ceq "x = N'abc123';") 'sqlcmd variable substituted'
Assert-Throws { Expand-SqlcmdVariables 'a $(OTHER)' @{ BOARD_PASSWORD = 'x' } } 'no value' 'an unknown sqlcmd variable is refused'
Assert-Throws { Expand-SqlcmdVariables 'a $(BOARD_PASSWORD)' @{ BOARD_PASSWORD = "a'b" } } 'single quote' 'a password with a single quote is refused'
$loginText = [IO.File]::ReadAllText((Join-Path $repo 'samples/McpTasks.RuntimeBoard/sql/board-readonly-login.sql'))
$loginExpanded = Expand-SqlcmdVariables $loginText @{ BOARD_PASSWORD = 'Zz9Zz9Zz9' }
Assert-True ($loginExpanded -notmatch '\$\(' -and $loginExpanded.Contains('Zz9Zz9Zz9') -and (Split-SqlBatches $loginExpanded).Count -ge 1) 'the real login script expands completely'
$genPw = New-SqlAdminPassword
$msg = Format-SqlFailure -Number 40615 -Message "Cannot open server. Password $genPw rejected" -Secrets @($genPw) -Step 'connecting'
Assert-True ($msg -notmatch [regex]::Escape($genPw) -and $msg -match 'SQL error 40615' -and $msg -match 'firewall') 'a SQL failure is shown with number and hint and masks the password'
Assert-True ((Format-SqlFailure -Number 18456 -Message 'x') -match 'Login failed' -and (Format-SqlFailure -Number 15151 -Message 'x') -match 'administrator') 'hints for a wrong login and missing rights'
Assert-Throws { Install-BoardLogin -AdminConnectionString 'Server=x;' -Password "a'b" } 'single quote' 'Install-BoardLogin refuses a quote in the password'
$pwKey = 'Pass' + 'word'   # built here so that the secret scanner does not read a fixture as a credential
Assert-True ((Get-ConnectionStringPassword "Server=s;Database=d;User Id=u;$pwKey=Ab12;") -ceq 'Ab12') 'password read from a connection string (to mask it)'
Assert-True ((New-BoardConnectionString 'srv.database.windows.net' 'app' 'Fixture1') -ceq "Server=srv.database.windows.net;Database=app;User Id=mcptasks_board;$pwKey=Fixture1;") 'board connection string format'
# PID files, on fixtures in a temporary root.
$bRoot = Join-Path ([IO.Path]::GetTempPath()) ('mcptasks-board-test-' + [guid]::NewGuid().ToString('N'))
try {
    $bDir = Get-EnvBoardDir -Name tst -Root $bRoot
    Assert-True ((Get-EnvBoardStatus -Name tst -Root $bRoot).HasState -eq $false) 'no state file: nothing recorded'
    Assert-True ((Stop-EnvBoard -Name tst -Root $bRoot) -ceq '') 'Stop-EnvBoard with nothing recorded does nothing'
    New-Item -ItemType Directory -Path $bDir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $bDir 'board.json'), '{"pid": 2147480000, "port": 18090}')
    $s1 = Get-EnvBoardStatus -Name tst -Root $bRoot
    Assert-True ($s1.HasState -and -not $s1.Running -and $s1.Port -eq 18090 -and $s1.Url -ceq 'http://127.0.0.1:18090') 'a PID that does not exist is not running'
    [IO.File]::WriteAllText((Join-Path $bDir 'board.json'), ('{"pid": ' + $PID + ', "port": 18091}'))
    Assert-True (-not (Get-EnvBoardStatus -Name tst -Root $bRoot).Running) 'a live PID of a process that is not dotnet is not the board'
    $r1 = Stop-EnvBoard -Name tst -Root $bRoot
    Assert-True ($r1 -match 'stale state removed' -and -not (Test-Path -LiteralPath $bDir) -and (Get-Process -Id $PID)) 'Stop-EnvBoard removes stale state and does not kill an unrelated process'
    New-Item -ItemType Directory -Path $bDir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $bDir 'board.json'), 'not json')
    Assert-True (-not (Get-EnvBoardStatus -Name tst -Root $bRoot).Running) 'an unreadable state file is not running'
    Assert-True ((Stop-EnvBoard -Name tst -Root $bRoot) -match 'stale') 'an unreadable state file is cleaned'
    Assert-True ((Get-EnvBoardDir -Name tst -Root $bRoot) -like '*.secrets*board-tst') 'the board folder is under .secrets (gitignored)'
    Assert-Throws { Get-EnvBoardDir -Name 'Bad_Name' } 'Invalid environment name' 'the board folder name follows the environment name rules'
    Assert-True (@(Get-LocalEnvNames -Root $bRoot).Count -eq 0) 'a board folder is not listed as an environment secrets file'
}
finally { if (Test-Path -LiteralPath $bRoot) { Remove-Item -LiteralPath $bRoot -Recurse -Force } }
$boardGit = (Read-Text '.gitignore')
Assert-True ($boardGit -match '(?m)^/\.secrets/') 'the folder of the board state and logs is gitignored (/.secrets/)'
$setupText2 = Read-Text 'deploy/azure/SETUP.md'
Assert-True ($setupText2 -match '(?m)^## 22\. Runtime board' -and $setupText2 -match 'Show-AzureBoard\.ps1' -and $setupText2 -match '127\.0\.0\.1' -and $setupText2 -match 'no login of its own') 'SETUP.md section 22 describes the board (CLD-064)'

Write-Host '== Service Bus: names and templates (CLD-067)'
$sbn = Get-ServiceBusName 'dev-dev1'
$asbn = Get-AppServiceBusName 'dev-dev1'
Assert-True ($asbn -cmatch '^sb-mt-[0-9a-f]{16}$' -and $asbn -cne $sbn -and (Get-RunNames 'dev-dev1').AppServiceBus -ceq $asbn) 'the sample server namespace: sb-mt- + 16 hex, different from the tests namespace of the same run'
Assert-True ($sbn -cmatch '^sb-mt-[0-9a-f]{16}$' -and $sbn.Length -ge 6 -and $sbn -cne (Get-ServiceBusName 'dev-dev2') -and (Get-RunNames 'dev-dev1').ServiceBus -ceq $sbn -and (Get-ServiceBusName 'run-') -cmatch '[0-9a-f]$') 'Service Bus name: sb-mt- + 16 hex, starts with a letter and ends with a letter or digit even for a run ID ending in -'
$sbb = Read-Text 'deploy/azure/modules/service-bus.bicep'
Assert-True ($sbb -match "name: 'Standard'" -and $sbb -match 'disableLocalAuth: true' -and $sbb -notmatch '(?i)listKeys|AuthorizationRules') 'Service Bus: Standard, local auth off, no SAS rule or key (CLD-067)'
$wq = ([regex]::Match($sbb, "(?s)resource workQueue.*?\n\}")).Value; $sq = ([regex]::Match($sbb, "(?s)resource signalQueue.*?\n\}")).Value
Assert-True ($wq -match "name: 'work'" -and $wq -match 'requiresSession: false' -and $wq -match "defaultMessageTimeToLive: 'PT10M'") 'queue work: no sessions, TTL 10 min (SBR-008)'
Assert-True ($sq -match "name: 'signals'" -and $sq -match 'requiresSession: true' -and $sq -match "defaultMessageTimeToLive: 'PT15M'" -and $sq -match "lockDuration: 'PT30S'") 'queue signals: sessions, TTL 15 min, lock 30 s (SBR-008)'
$sqTtl = [regex]::Match($sq, "defaultMessageTimeToLive: '(PT[0-9HMS]+)'").Groups[1].Value
Assert-True ($sqTtl -and [Xml.XmlConvert]::ToTimeSpan($sqTtl) -ge [TimeSpan]::FromMinutes(10)) 'queue signals: TTL at least 10 min (the leader session messages live 10 min, SBR-008)'
foreach ($q in $wq, $sq) { Assert-True ($q -match "lockDuration: 'PT30S'" -and $q -match 'maxDeliveryCount: 10' -and $q -match 'deadLetteringOnMessageExpiration: false' -and $q -match 'requiresDuplicateDetection: false') 'queue: lock 30 s, 10 deliveries, no dead-lettering on expiry, no duplicate detection (SBR-008)' }
Assert-True ($sbb -match '69a216fc-b8fb-44d8-bc22-1f3c2cd27a39' -and $sbb -match '4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0' -and ([regex]::Matches($sbb, 'scope: namespace')).Count -eq 2 -and $sbb -match 'principalType: p\.type' -and $sbb -notmatch '(?i)Data Owner|090c5cfd') 'Service Bus: Data Sender and Data Receiver at the namespace, no Data Owner (CLD-068)'
$main = Read-Text 'deploy/azure/main.bicep'
Assert-True ($main -match 'param deployServiceBus bool = false' -and $main -match "param dataPrincipalId string = ''") 'main.bicep: Service Bus and the test principal are off by default'
Assert-True ($main -match "var appBroker = deployHosting && deployServiceBus" -and $main -match "module serviceBus 'modules/service-bus\.bicep' = if \(deployServiceBus\)" -and $main -match "(?s)module appServiceBus 'modules/service-bus\.bicep' = if \(appBroker\).*?namespaceName: appServiceBusName.*?principals: appPrincipals" -and $main -match '(?s)module serviceBus .*?principals: testPrincipals' -and $main -match 'serviceBusNamespace: appServiceBus\.\?outputs\.fullyQualifiedNamespace') 'main.bicep: the tests namespace with the test identity only; a deployed server always gets its own namespace with the managed identity only (exclusive leader session, CLD-067)'
Assert-True ($main -match '(?s)var testPrincipals = empty\(dataPrincipalId\).*?var appPrincipals = deployHosting \?.*?identityPrincipalId') 'main.bicep: the data principals are the test identity and, with hosting, the managed identity'
$ca = Read-Text 'deploy/azure/modules/container-apps.bicep'
foreach ($s in 'ServiceBus__Namespace', 'Sample__ManagedIdentityClientId') { Assert-True ($ca.Contains("name: '$s'")) "container-apps.bicep sets $s (CLD-069)" }
Assert-True ($ca -match "(?s)name: 'Tasks__Provider'\s*value: 'sqlserver'" -and $ca -match '(?m)^var brokerEnv = empty\(serviceBusNamespace\)' -and $ca -match '(?m)^var azureIdentityEnv = \(!empty\(serviceBusNamespace\) \|\| scaleToZero\)' -and $ca -match 'concat\(\[[\s\S]*?\], brokerEnv, azureIdentityEnv\)') 'the app and the job run on SQL Server and get the broker settings only when a namespace is given'
Assert-True (([regex]::Matches($ca, "env: concat\(commonEnv, \[\s*\{\s*name: 'ConnectionStrings__Tasks'")).Count -eq 2 -and $ca -notmatch "name: 'ConnectionStrings__TasksControl'") 'the app and the job always get the SQL connection string, and TasksControl is never set'

Write-Host '== Service Bus: scripts (CLD-068, CLD-069)'
function global:az { throw 'az must not be called' }   # a real run (no -DryRun) must stop before any az call
Assert-Throws { & (Join-Path $PSScriptRoot 'Invoke-AzureUp.ps1') -RunId t1 -Location westeurope -Owner x -DeployServiceBus -DataPrincipalId 'not-a-guid' } 'not an object id' 'Invoke-AzureUp refuses a principal id that is not a GUID'
Remove-Item -Path 'Function:/az' -ErrorAction SilentlyContinue
$upText = Read-Text 'eng/azure/Invoke-AzureUp.ps1'
Assert-True ($upText -match "deployServiceBus\s+= @\{ value = \[bool\]\`$DeployServiceBus \}" -and $upText -match '\[switch\]\$DeployServiceBus') 'Invoke-AzureUp: Service Bus is a switch, off by default'
Assert-True ((Read-Text '.github/workflows/azure.yml') -notmatch '(?i)DeployServiceBus|Invoke-AzureTier|servicebus') 'the CI workflows are unchanged: no Service Bus (workflows come later)'
$dp = ConvertTo-DataPrincipal -UserType user -ObjectId ' AAAAAAAA-0000-0000-0000-000000000001 '
Assert-True ($dp.Id -ceq 'aaaaaaaa-0000-0000-0000-000000000001' -and $dp.Type -ceq 'User') 'data principal: a user object id, trimmed and lower case'
Assert-True ((ConvertTo-DataPrincipal -UserType servicePrincipal -ObjectId 'aaaaaaaa-0000-0000-0000-000000000001').Type -ceq 'ServicePrincipal' -and $null -eq (ConvertTo-DataPrincipal -UserType user -ObjectId '') -and $null -eq (ConvertTo-DataPrincipal -UserType user -ObjectId 'Request_ResourceNotFound')) 'data principal: a service principal sign-in; nothing or an error text gives none'
Assert-True ((Get-PermissionAdvice -Roles @('Contributor') -ProfileName database -ServiceBus).Level -eq 'warn' -and (Get-PermissionAdvice -Roles @('Contributor') -ProfileName database -ServiceBus).Message -match 'Data Sender' -and (Get-PermissionAdvice -Roles @('Owner') -ProfileName database -ServiceBus).Level -eq 'ok' -and (Get-PermissionAdvice -Roles @('Contributor') -ProfileName database).Level -eq 'ok') 'permissions: -WithServiceBus needs a role that writes role assignments; the database profile alone needs only Contributor'
Assert-True (@(Get-EnvRequiredProviders database -ServiceBus) -contains 'Microsoft.ServiceBus' -and @(Get-EnvRequiredProviders hosting) -notcontains 'Microsoft.ServiceBus') 'providers: ServiceBus only with its switch'
$planSb = Get-EnvPlan -Name dev1 -ProfileName database -Databases 1 -Sku S1 -ExpiresHours 8 -Prices $prices -ServiceBus
$tgSb = New-EnvTags $planSb
Assert-True ($tgSb['env-servicebus'] -ceq 'on' -and -not (New-EnvTags $planDb).ContainsKey('env-servicebus')) 'tag env-servicebus only with the switch'
$planTxt = (Format-EnvPlan -Plan $planSb -Location westeurope) -join "`n"
Assert-True ($planTxt -match 'service bus\s+: sb-mt-' -and $planTxt -match 'service bus Standard') 'the plan shows the namespace and its cost line'
$rowSb = Get-EnvRow -Group ([pscustomobject]@{ name = 'rg-mcptasks-dev-dev1'; location = 'x'; tags = [pscustomobject]@{ 'env-name' = 'dev1'; 'env-profile' = 'database'; 'env-databases' = '1'; 'env-sku' = 'S1'; 'env-servicebus' = 'on'; created = '2026-12-04T10:00:00Z'; expires = '2026-12-04T18:00:00Z' } }) -Now ([datetime]::Parse('2026-12-04T12:00:00Z', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal)) -Prices $prices
Assert-True ([math]::Abs($rowSb.CostSoFarUsd - (2 * 0.0403 + 2 * 0.0135)) -lt 0.001) 'Show counts the Service Bus hours in the cost so far'
$startText = Read-Text 'eng/azure/Start-AzureEnv.ps1'
Assert-True (([regex]::Matches($startText, '@svcArgs')).Count -eq 3 -and ([regex]::Matches($startText, '-Database app @svcArgs')).Count -eq 2) 'Start passes the services to all three deployments'
Assert-True ($startText -match "\`$doc\['serviceBus'\]" -and $startText -match 'Get-EnvServiceLoadCommands') 'Start saves the namespace and prints its load line'
$svcLines = @(Get-EnvServiceLoadCommands -Path 'C:\x\azure-env-dev1.json' -ServiceBus)
Assert-True ($svcLines.Count -eq 1 -and $svcLines[0] -match 'MCPTASKS_SERVICEBUS_NAMESPACE.*\.serviceBus\.namespace') 'the load line reads the namespace'
function global:az { throw 'az must not be called in a dry run' }
$drySb = (& $startScript -Name dev1 -Location westeurope -WithServiceBus -DryRun *>&1 | Out-String)
$drySbHost = (& $startScript -Name dev1 -Location westeurope -Profile hosting -WithServiceBus -DryRun *>&1 | Out-String)
Remove-Item -Path 'Function:/az' -ErrorAction SilentlyContinue
Assert-True ($drySb -notmatch 'must not be called' -and $drySbHost -notmatch 'must not be called') 'dry runs with Service Bus call no az command'
Assert-True ($drySb -match 'provider show --namespace Microsoft\.ServiceBus' -and $drySb -match 'az ad signed-in-user show --query id' -and ([regex]::Matches($drySb, 'Service Bus namespace sb-mt-[0-9a-f]{16} \(Standard')).Count -eq 1) 'dry run: the provider, the object id and one deployment with the namespace (database profile)'
$hostAppNs = (Get-RunNames 'dev-dev1').AppServiceBus
Assert-True (([regex]::Matches($drySbHost, 'Service Bus namespace sb-mt-[0-9a-f]{16} \(Standard')).Count -eq 3 -and $drySbHost -match "sample server provider sqlserver, with the signal broker on $hostAppNs" -and $drySbHost -match "Service Bus namespace $hostAppNs of the sample server" -and $drySbHost -match "app broker\s+: $hostAppNs") 'dry run (hosting): the tests namespace in all three deployments, the server with the broker on its own namespace'
Assert-True ($dryHost -notmatch 'Service Bus namespace' -and $dryHost -match 'sample server provider sqlserver' -and $dryDb -notmatch 'signed-in-user show --query id') 'without the switch nothing changes: no Service Bus, no object id lookup'

Write-Host '== broker tier (CLD-070 to CLD-072)'
Assert-True ($prices.serviceBus.standardBasePerHour -eq 0.0135) 'prices.json: Service Bus Standard 0.0135 USD per hour'
$u = [pscustomobject]@{ databases = @(); containerApps = @(); environmentHours = 0; serviceBusHours = 1.2; runnerMinutes = 0 }
$ue = Get-RunCostEstimate -Usage $u -Prices $prices
Assert-True ([math]::Abs($ue.AzureUsd - (2 * 0.0135)) -lt 0.0001 -and @($ue.Lines).Count -eq 1) 'the estimate counts Service Bus per started hour'
$tb = Get-TierCost -Definition (Get-TierDefinition -Tier broker) -Prices $prices
$tbw = Get-TierCost -Definition (Get-TierDefinition -Tier broker -WithSample) -Prices $prices
$tbs = Get-TierCost -Definition (Get-TierDefinition -Tier broker -SystemTests) -Prices $prices
Write-Host ("       tier broker {0} USD, broker with the sample {1} USD, broker with system tests {2} USD" -f $tb.PeriodUsd, $tbw.PeriodUsd, $tbs.PeriodUsd)
Assert-True ([math]::Abs($tb.PeriodUsd - 0.1143) -lt 0.0005 -and [math]::Abs($tbw.PeriodUsd - 0.5359) -lt 0.0005 -and [math]::Abs($tbs.PeriodUsd - 1.2092) -lt 0.0005) 'tier estimates: broker 0.1143, broker with the sample 0.5359 (two namespaces), broker with system tests 1.2092 USD (CLD-072)'
$dB = Get-TierDefinition -Tier broker; $dW = Get-TierDefinition -Tier broker -WithSample; $dS = Get-TierDefinition -Tier broker -SystemTests
Assert-True ($dB.ServiceBus -and $dB.Profile -eq 'database' -and $dB.Sku -eq 'S2' -and $dB.Databases -eq 1 -and $dW.Profile -eq 'hosting' -and $dS.Profile -eq 'hosting' -and $dS.WithSample -and $dS.RunHours -eq 3) 'tiers: broker = one S2 database (like the fast tier) with Service Bus; -WithSample and -SystemTests = hosting on SQL Server with the broker'
$n1 = New-TierEnvName -Tier broker; $n2 = New-TierEnvName -Tier broker
Assert-True ((Test-EnvName $n1) -and $n1 -cmatch '^t-broker-[a-z0-9]{6}$' -and $n1 -cne $n2 -and (New-TierEnvName -Tier broker -Suffix abc123) -ceq 't-broker-abc123') 'tier environment names: t-<tier>-<6 random>, valid environment names'
$fakeSecrets = '{"resourceGroup":"rg-mcptasks-dev-x","appName":"ca-sample","baseUrl":"https://x.example.invalid","databases":[{"name":"db1","connectionString":"db1-cs"}],"appDatabase":{"connectionString":"app-cs"},"serviceBus":{"namespace":"sb.example.invalid"}}' | ConvertFrom-Json
$appNsSecrets = '{"databases":[{"connectionString":"db1-cs"}],"serviceBus":{"namespace":"tests.example.invalid","appNamespace":"app.example.invalid"}}' | ConvertFrom-Json
Assert-True ((Get-TierTestEnv -Tier broker -Secrets $appNsSecrets).Tests['MCPTASKS_SERVICEBUS_NAMESPACE'] -ceq 'tests.example.invalid') 'the tests never get the namespace of the running server (appNamespace)'
$tbEnv = Get-TierTestEnv -Tier broker -Secrets $fakeSecrets
Assert-True ($tbEnv.Tests['MCPTASKS_SERVICEBUS_NAMESPACE'] -ceq 'sb.example.invalid' -and $tbEnv.Tests['MCPTASKS_SQLSERVER_CONNECTION'] -ceq 'db1-cs' -and $tbEnv.System['MCPTASKS_SQLSERVER_CONNECTION'] -ceq 'app-cs' -and $tbEnv.System['MCPTASKS_SYSTEM_TARGET'] -ceq 'azure' -and $tbEnv.System['MCPTASKS_AZURE_APP_NAME'] -ceq 'ca-sample') 'broker tier variables: namespace and db1 for the tests, the CLD-025 set with the app database for the system step'
$lsFile = Join-Path ([IO.Path]::GetTempPath()) ("mcptasks-loadsecrets-$([guid]::NewGuid().ToString('N')).json")
try {
    $lsDoc = [ordered]@{ environment = 'x'; server = 'sql-x.example.invalid'; databases = @([ordered]@{ name = 'db1'; connectionString = 'db1-cs' })
        serviceBus = [ordered]@{ namespace = 'tests.example.invalid'; appNamespace = '' }; appDatabase = [ordered]@{ name = 'app'; connectionString = 'app-cs' } }
    [void](Save-EnvSecrets -Path $lsFile -Document $lsDoc)
    $lsMsg = ''; try { [void](Read-LoadSecrets -Path $lsFile) } catch { $lsMsg = $_.Exception.Message }
    Assert-True ($lsMsg -match 'serviceBus\.appNamespace' -and $lsMsg -match 'baseUrl' -and $lsMsg -notmatch 'app-cs' -and $lsMsg -match 'Top-level keys present: environment, server, databases, serviceBus, appDatabase') 'load measurement: a missing value is named with the top-level keys, no values'
    $lsDoc['serviceBus']['appNamespace'] = 'app.example.invalid'; $lsDoc['baseUrl'] = 'https://x.example.invalid'
    [void](Save-EnvSecrets -Path $lsFile -Document $lsDoc)
    $lsR = Read-LoadSecrets -Path $lsFile
    Assert-True ($lsR.BaseUrl -ceq 'https://x.example.invalid' -and $lsR.AppNs -ceq 'app.example.invalid' -and $lsR.Conn -ceq 'app-cs' -and $lsR.SqlName -ceq 'sql-x') 'load measurement: the file written by Save-EnvSecrets is read back'
}
finally { Remove-Item -LiteralPath $lsFile -Force -ErrorAction SilentlyContinue }
Assert-Throws { Get-TierTestEnv -Tier broker -Secrets ('{"databases":[]}' | ConvertFrom-Json) } 'no Service Bus namespace' 'a secrets file without the namespace fails clearly'
Assert-True ((@(Get-TierTestEnvNames -Tier broker -SystemTests) -join ',') -match 'MCPTASKS_AZURE_BASE_URL' -and @(Get-TierTestEnvNames -Tier broker).Count -eq 2) 'the dry run names the variables without reading a file'
$tierScript = Join-Path $PSScriptRoot 'Invoke-AzureTier.ps1'
$errs = $null; $toks = $null
[void][Management.Automation.Language.Parser]::ParseFile($tierScript, [ref]$toks, [ref]$errs)
Assert-True (@($errs).Count -eq 0) 'Invoke-AzureTier.ps1 parses'
function global:az { throw 'az must not be called in a dry run' }
$dryTb = (& $tierScript -Tier broker -Location westeurope -Name t-broker-test01 -DryRun *>&1 | Out-String)
$dryTbw = (& $tierScript -Tier broker -Location westeurope -Name t-broker-test01 -WithSample -DryRun *>&1 | Out-String)
$dryTbs = (& $tierScript -Tier broker -Location westeurope -Name t-broker-test01 -SystemTests -BudgetUsd 1.60 -DryRun *>&1 | Out-String)
Remove-Item -Path 'Function:/az' -ErrorAction SilentlyContinue
foreach ($o in $dryTb, $dryTbw, $dryTbs) { Assert-True ($o -notmatch 'must not be called' -and $o -match 'dry run done') 'tier dry run calls no az command and finishes' }
Assert-True ($dryTbw -match 'Service Bus namespace sb-mt-[0-9a-f]{16} of the sample server' -and $dryTb -notmatch 'of the sample server') 'broker tier dry run: the sample server (only with -WithSample) gets its own namespace'
Assert-True ($dryTb -match 'Service Bus namespace sb-mt-' -and $dryTb -notmatch '== 6\. sample server' -and $dryTb -match 'test-azure-fast\.ps1 -Tier broker' -and $dryTbw -match '== 6\. sample server' -and $dryTbw -notmatch 'McpTasks\.SystemTests' -and $dryTb -notmatch 'McpTasks\.SystemTests' -and $dryTbs -match 'McpTasks\.SystemTests') 'broker tier dry run: Service Bus and the tests; the sample server only with -WithSample; system scenarios only with -SystemTests'
foreach ($o in $dryTb, $dryTbw) {
    $iTest = $o.IndexOf('test-azure-fast.ps1 -Tier'); $iDown = $o.IndexOf('== teardown: Stop-AzureEnv.ps1')
    Assert-True ($iTest -ge 0 -and $iDown -gt $iTest -and $o -match 'az group delete --name rg-mcptasks-dev-t-') 'the teardown runs after the tests and deletes the group'
    Assert-True ($o -notmatch 'Password=' -and $o -notmatch '[A-Za-z0-9]{32}') 'tier dry run output holds no password'
}
Assert-Throws { & $tierScript -Tier broker -Location westeurope -SystemTests -DryRun } 'above the budget' 'broker with system tests (1.2092 USD) is refused at the default budget of 1.00 USD'
Assert-Throws { & $tierScript -Tier other -Location westeurope -DryRun } 'Invalid -Tier' 'an unknown tier is refused'
$tierText = Read-Text 'eng/azure/Invoke-AzureTier.ps1'
Assert-True ($tierText -match '(?s)finally \{.*?Restore-EnvVars \$saved.*?Stop-AzureEnv\.ps1" -Name \$Name -Yes' -and $tierText -match '\$started = \$true' -and $tierText -notmatch 'Write-Host[^\r\n]*\$env2\.(Tests|System)\[') 'Invoke-AzureTier: the teardown is in finally, the caller variables are restored, values are never printed (CLD-071)'
$fastText = Read-Text 'eng/test-azure-fast.ps1'
Assert-True ($fastText -match "ValidateSet\('sqlserver', 'broker'\)" -and $fastText -match 'tests/McpTasks\.Durable\.AzureServiceBus\.Tests' -and $fastText -notmatch 'PostgreSql\.Tests') 'test-azure-fast.ps1: tiers sqlserver (default) and broker, no PostgreSQL step'
Assert-True ($fastText -match "(?s)Invoke-Step 'core unit tests'.*?Conformance'\)\s*if \(\`$Tier -eq 'broker'\) \{\s*Invoke-Step '[^']*Broker=Real[^']*' @\(\s*'test', '--project', 'tests/McpTasks\.Durable\.SqlServer\.Tests', '--no-build',\s*'--filter-trait', 'Broker=Real', '--filter-not-trait', 'Server=Own'\)\s*Invoke-Step 'Service Bus broker tests") 'broker tier: the fast subset on Azure SQL, then the SQL Server Broker=Real tests, then the Service Bus tests; the sqlserver steps unchanged (CLD-070)'
Assert-True (([regex]::Matches($fastText, "'test', '--project', \`$project, '--no-build', '--filter-trait', 'Category=Azure'")).Count -eq 1 -and $fastText -match "if \(\`$Tier -eq 'broker' -and -not \`$env:MCPTASKS_SERVICEBUS_NAMESPACE\)" -and $fastText -notmatch 'Start-Job|-Parallel|&\s*$') 'test-azure-fast.ps1: the Service Bus project runs with Category=Azure, the broker tier needs the namespace, steps run one after the other (exclusive leader session)'
$authStep = [regex]::Match($fastText, "(?s)Invoke-Step 'Service Bus broker tests.*?finally \{[^\r\n]*\}\r?\n\}").Value
Assert-True ($authStep -match "'test', '--project', \`$authProject, '--no-build', '--filter-trait', 'Broker=Real'\)" -and $fastText -match "\`$authProject = 'tests/McpTasks\.AuthenticatedSample\.Tests'" -and $authStep -match 'Get-AuthSamplePair \$savedPairs' -and $authStep -match 'finally \{ \$env:MCPTASKS_SERVICEBUS_QUEUE_PAIRS = \$savedPairs \}' -and $authStep -notmatch 'filter-not-trait|filter-namespace') 'test-azure-fast.ps1: the authenticated sample step runs last in the broker block with exactly Broker=Real, its own process, one pair, the variable restored (CLD-076)'
Assert-True (([regex]::Matches($fastText, 'AuthenticatedSample')).Count -ge 2 -and $fastText.IndexOf("if (`$Tier -eq 'broker') {") -lt $fastText.IndexOf('Authenticated sample broker tests')) 'test-azure-fast.ps1: the authenticated sample is only in the broker tier, the sqlserver tier is unchanged (CLD-076)'
Invoke-Expression ([regex]::Match($fastText, '(?s)function Get-AuthSamplePair.*?\r?\n\}').Value)
Assert-True ((Get-AuthSamplePair '1,2,3,4') -ceq '1' -and (Get-AuthSamplePair '7') -ceq '7' -and $null -eq (Get-AuthSamplePair '') -and $null -eq (Get-AuthSamplePair $null) -and $null -eq (Get-AuthSamplePair '1;2')) 'authenticated sample pair: the first number of the set, none without a set (CLD-076)'
$specText76 = Read-Text 'docs/specs/cloud.md'; $setupText76 = Read-Text 'deploy/azure/SETUP.md'
Assert-True ($specText76 -match '\| CLD-076 \|' -and $setupText76 -match '(?m)^### 23\.6 ') 'CLD-076 is in the spec and SETUP.md section 23.6 describes it'
$savedSb = $env:MCPTASKS_SERVICEBUS_NAMESPACE; $savedSq = $env:MCPTASKS_SQLSERVER_CONNECTION
$env:MCPTASKS_SERVICEBUS_NAMESPACE = $null; $env:MCPTASKS_SQLSERVER_CONNECTION = $null
$qo = & $psExe -NoProfile -File (Join-Path $repo 'eng/test-azure-fast.ps1') -Tier broker 2>&1 | Out-String; $qe = $LASTEXITCODE
$env:MCPTASKS_SQLSERVER_CONNECTION = 'Server=example.invalid'
$bo = & $psExe -NoProfile -File (Join-Path $repo 'eng/test-azure-fast.ps1') -Tier broker 2>&1 | Out-String; $be = $LASTEXITCODE
$env:MCPTASKS_SERVICEBUS_NAMESPACE = $savedSb; $env:MCPTASKS_SQLSERVER_CONNECTION = $savedSq
Assert-True ($qe -eq 2 -and $qo -match 'MCPTASKS_SQLSERVER_CONNECTION is not set' -and $be -eq 2 -and $bo -match 'MCPTASKS_SERVICEBUS_NAMESPACE is not set') 'test-azure-fast.ps1 exits 2 with a clear message when a tier variable is unset (CLD-070)'
$setupText3 = Read-Text 'deploy/azure/SETUP.md'
Assert-True ($setupText3 -match '(?m)^## 23\. Broker tier' -and $setupText3.Contains('0.1143') -and $setupText3.Contains('0.5359') -and $setupText3.Contains('1.2092') -and $setupText3 -match 'leader' -and $setupText3 -match 'Broker=Real' -and $setupText3 -match 'Invoke-AzureTier\.ps1' -and $setupText3 -match 'MCPTASKS_SERVICEBUS_NAMESPACE' -and $setupText3 -match '\| 11 \|.*\| 23 \|') 'SETUP.md section 23 quotes the tier costs and variables; the checklist names it (CLD-072)'

Write-Host '== parity run: the same stages with and without the broker (CLD-073 to CLD-075)'
$sbb2 = Read-Text 'deploy/azure/modules/service-bus.bicep'
$nwq = ([regex]::Match($sbb2, "(?s)resource numberedWorkQueues.*?\n\}\]")).Value; $nsq = ([regex]::Match($sbb2, "(?s)resource numberedSignalQueues.*?\n\}\]")).Value
Assert-True ($sbb2 -match '@maxValue\(16\)\s*param numberedQueuePairs int = 0' -and $nwq -match 'range\(1, numberedQueuePairs\)' -and $nwq -match "name: 'work-\$\{i\}'" -and $nsq -match "name: 'signals-\$\{i\}'") 'service-bus.bicep: numbered pairs work-<n>/signals-<n>, 0 to 16, default none (CLD-073)'
foreach ($pair in @(@($wq, $nwq), @($sq, $nsq))) {
    $propsOf = { param($t) ([regex]::Match($t, '(?s)properties: \{.*?\}')).Value -replace '\s+', ' ' }
    Assert-True ((& $propsOf $pair[0]) -ceq (& $propsOf $pair[1]) -and (& $propsOf $pair[1]).Length -gt 20) 'a numbered queue has exactly the settings of its unnumbered queue (SBR-008, CLD-073)'
}
$main2 = Read-Text 'deploy/azure/main.bicep'
Assert-True ($main2 -match "(?s)module serviceBus 'modules/service-bus\.bicep'.*?numberedQueuePairs: 16" -and ([regex]::Match($main2, "(?s)module appServiceBus 'modules/service-bus\.bicep'.*?\n\}")).Value -notmatch 'numberedQueuePairs') 'main.bicep: 16 pairs in the tests namespace, none in the sample server namespace (CLD-073)'
$pdS = Get-ParityDefinition -Tier sqlserver; $pdB = Get-ParityDefinition -Tier broker
Assert-True ($pdS.Profile -eq 'hosting' -and $pdS.Databases -eq 5 -and $pdS.Sku -eq 'S2' -and -not $pdS.ServiceBus -and $pdB.ServiceBus -and $pdB.Databases -eq 5 -and $pdB.RunHours -eq 3 -and $pdS.ExpiresHours -eq 4 -and @(Get-EnvDatabaseNames -ProfileName hosting -Databases $pdS.Databases).Count -eq 6) 'parity setups: identical hosting environments (5 test databases + app = 6, S2), Service Bus only for broker'
Assert-Throws { Get-ParityDefinition -Tier sqlserver -Groups @('g1', 'g2', 'g3', 'g4', 'g5') } '1 to 4 groups' 'at most 4 full groups (cost rule)'
$pnS = New-ParityEnvName -Tier sqlserver; $pnB = New-ParityEnvName -Tier broker
Assert-True ((Test-EnvName $pnS) -and $pnS -cmatch '^p-sql-[a-z0-9]{6}$' -and (Test-EnvName $pnB) -and $pnB -cmatch '^p-sb-[a-z0-9]{6}$' -and (New-ParityEnvName -Tier broker -Suffix abc123) -ceq 'p-sb-abc123') 'parity environment names: p-sql-/p-sb- + 6 random, valid environment names'
$pcS = Get-ParityCost -Definition $pdS -Prices $prices; $pcB = Get-ParityCost -Definition $pdB -Prices $prices
Write-Host ("       parity sqlserver {0} USD, parity broker {1} USD" -f $pcS.PeriodUsd, $pcB.PeriodUsd)
Assert-True ([math]::Abs($pcS.PeriodUsd - 2.3382) -lt 0.0005 -and [math]::Abs($pcB.PeriodUsd - 2.4192) -lt 0.0005 -and $pcB.PeriodUsd -lt 3.00) 'parity estimates: sqlserver 2.3382, broker 2.4192 USD, both under the default budget 3.00 (CLD-075)'
$qp = Get-ParityQueuePairs -Groups @('g1', 'g2', 'g3', 'g4')
$allNums = @($qp.Values | ForEach-Object { $_ -split ',' } | ForEach-Object { [int]$_ })
Assert-True ($qp['fast'] -ceq '1,2,3,4' -and $qp['g1'] -ceq '5,6,7' -and $qp['g4'] -ceq '14,15,16' -and $allNums.Count -eq 16 -and @($allNums | Sort-Object -Unique).Count -eq 16 -and ($allNums | Measure-Object -Maximum).Maximum -eq 16) 'queue pair sets: disjoint, within 1..16, fast 1-4, 3 per group'
$psec = '{"databases":[{"connectionString":"db1-cs"},{"connectionString":"db2-cs"},{"connectionString":"db3-cs"}],"serviceBus":{"namespace":"tests.example.invalid","appNamespace":"app.example.invalid"}}' | ConvertFrom-Json
$peB = Get-ParityStageEnv -Tier broker -Secrets $psec -DatabaseIndex 2 -QueuePairs '8,9,10'
$peS = Get-ParityStageEnv -Tier sqlserver -Secrets $psec -DatabaseIndex 0
Assert-True ($peB['MCPTASKS_SQLSERVER_CONNECTION'] -ceq 'db3-cs' -and $peB['MCPTASKS_SERVICEBUS_NAMESPACE'] -ceq 'tests.example.invalid' -and $peB['MCPTASKS_SERVICEBUS_QUEUE_PAIRS'] -ceq '8,9,10') 'broker stage variables: its database, the TESTS namespace, its pair set'
Assert-True ($peS['MCPTASKS_SQLSERVER_CONNECTION'] -ceq 'db1-cs' -and $peS.Contains('MCPTASKS_SERVICEBUS_NAMESPACE') -and $null -eq $peS['MCPTASKS_SERVICEBUS_NAMESPACE'] -and $peS.Contains('MCPTASKS_SERVICEBUS_QUEUE_PAIRS') -and $null -eq $peS['MCPTASKS_SERVICEBUS_QUEUE_PAIRS']) 'sqlserver stage variables: the Service Bus variables are removed (no broker mode from the shell)'
Assert-Throws { Get-ParityStageEnv -Tier broker -Secrets $psec -DatabaseIndex 5 -QueuePairs '1' } 'no test database number 6' 'a missing database fails clearly'
Assert-Throws { Get-ParityStageEnv -Tier broker -Secrets $psec -DatabaseIndex 0 -QueuePairs '1;2' } 'Invalid queue pair set' 'a malformed pair set is refused'
$logText = "Test run summary: Passed!`n  total: 10`n  failed: 0`n  succeeded: 9`n  skipped: 1`n  duration: 3s`nTest run summary: Failed!`n  total: 5`n  failed: 2`n  succeeded: 3`n  skipped: 0`n"
$lc = Get-TestLogCounts $logText
Assert-True ($lc.Total -eq 15 -and $lc.Failed -eq 2 -and $lc.Succeeded -eq 12 -and $lc.Skipped -eq 1 -and $null -eq (Get-TestLogCounts 'no summary').Total) 'test log counts: summed over every test summary; none without a summary'
$sumLines = Format-ParitySummary -Tier broker -Name p-sb-abc123 -LogDir 'TestResults/x' -Teardown 'done, verified clean' -Stages @(
    [pscustomobject]@{ Name = 'fast'; Status = 'passed'; Counts = $lc; Seconds = 12; Logs = @('fast.log') },
    [pscustomobject]@{ Name = 'full'; Status = 'FAILED'; Counts = $null; Seconds = 3; Logs = @() },
    [pscustomobject]@{ Name = 'inspector'; Status = 'skipped'; Counts = $null; Seconds = 0; Logs = @() })
$sumText = $sumLines -join "`n"
Assert-True ($sumText -match 'setup broker, environment p-sb-abc123' -and $sumText -match 'fast\s+passed\s+12 s\s+total 15, failed 2' -and $sumText -match 'full\s+FAILED' -and $sumText -match 'inspector\s+skipped' -and $sumText -match 'log: fast\.log' -and $sumText -match 'teardown\s+done, verified clean') 'summary: one line per stage with status, seconds, counts and logs, then the teardown (CLD-075)'
$parityScript = Join-Path $PSScriptRoot 'Invoke-AzureParity.ps1'
$errs = $null; $toks = $null
[void][Management.Automation.Language.Parser]::ParseFile($parityScript, [ref]$toks, [ref]$errs)
Assert-True (@($errs).Count -eq 0) 'Invoke-AzureParity.ps1 parses'
function global:az { throw 'az must not be called in a dry run' }
$dryPs = (& $parityScript -Tier sqlserver -Location westeurope -Name p-sql-test01 -DryRun *>&1 | Out-String -Width 400)   # wide: no line is wrapped
$dryPb = (& $parityScript -Tier broker -Location westeurope -Name p-sb-test01 -DryRun *>&1 | Out-String -Width 400)
Remove-Item -Path 'Function:/az' -ErrorAction SilentlyContinue
foreach ($o in $dryPs, $dryPb) {
    Assert-True ($o -notmatch 'must not be called' -and $o -match 'Parity run (sqlserver|broker) dry run done') 'parity dry run calls no az command and finishes'
    $i1 = $o.LastIndexOf('test-azure-fast.ps1 -Tier'); $i2 = $o.LastIndexOf('Invoke-AzureFullGroup.ps1 -GroupName g4 -NoBuild'); $i3 = $o.LastIndexOf('Start-InspectorEnv.ps1 -Mode auto -Target azure -AzureEnv'); $iD = $o.IndexOf('== teardown: Stop-AzureEnv.ps1')
    Assert-True ($i1 -ge 0 -and $i2 -gt $i1 -and $i3 -gt $i2 -and $iD -gt $i3 -and $o -match 'az group delete --name rg-mcptasks-dev-p-' -and $o -match '== summary: setup') 'parity dry run: fast, full, inspector, then the teardown and the summary'
    Assert-True ($o -match 'databases\s+: db1, db2, db3, db4, db5, app\s+\(S2 each\)' -and $o -notmatch 'Password=') 'parity dry run: 6 S2 databases, no password'
}
Assert-True ($dryPs -match 'test-azure-fast\.ps1 -Tier sqlserver' -and $dryPs -notmatch 'Service Bus namespace sb-mt-' -and $dryPs -match 'remove MCPTASKS_SERVICEBUS_NAMESPACE' -and $dryPs -notmatch 'QUEUE_PAIRS=') 'parity sqlserver: polling, no Service Bus, the broker variables removed'
Assert-True ($dryPb -match 'test-azure-fast\.ps1 -Tier broker' -and $dryPb -match 'Service Bus namespace sb-mt-[0-9a-f]{16} of the sample server' -and $dryPb -match 'QUEUE_PAIRS=1,2,3,4' -and $dryPb -match 'GroupName g1 -NoBuild' -and $dryPb -match 'QUEUE_PAIRS=14,15,16' -and $dryPb -match 'wait 120 s') 'parity broker: Service Bus, the sample with the broker on its own namespace, disjoint pair sets, the role wait'
Assert-Throws { & $parityScript -Tier broker -Location westeurope -BudgetUsd 1.00 -DryRun } 'above the budget' 'the parity run is refused above the budget'
Assert-Throws { & $parityScript -Tier other -Location westeurope -DryRun } 'Invalid -Tier' 'an unknown parity setup is refused'
$parityText = Read-Text 'eng/azure/Invoke-AzureParity.ps1'
Assert-True ($parityText -match '(?s)finally \{.*?Stop-Process.*?Restore-EnvVars \$saved.*?Stop-AzureEnv\.ps1" -Name \$Name -Yes.*?Format-ParitySummary' -and $parityText -match '\$started = \$true' -and $parityText -notmatch 'Write-Host[^\r\n]*\$(secrets|vars)\b' -and $parityText -match "TestResults/azure-parity/") 'Invoke-AzureParity: group processes stopped, variables restored, teardown and summary in finally; values never printed; logs under TestResults (CLD-074, CLD-075)'
$setupText4 = Read-Text 'deploy/azure/SETUP.md'
Assert-True ($setupText4 -match '(?m)^## 24\. Parity run' -and $setupText4.Contains('2.3382') -and $setupText4.Contains('2.4192') -and $setupText4 -match 'MCPTASKS_SERVICEBUS_QUEUE_PAIRS' -and $setupText4 -match 'Invoke-AzureParity\.ps1' -and $setupText4 -match '\| 12 \|.*\| 24 \|') 'SETUP.md section 24 quotes the parity costs and variables; the checklist names it (CLD-075)'

Write-Host '== monitoring module (CLD-077 to CLD-080)'
$monB = Read-Text 'deploy/azure/modules/monitoring.bicep'
$mainM = Read-Text 'deploy/azure/main.bicep'
$caM = Read-Text 'deploy/azure/modules/container-apps.bicep'
$wsB = Read-Text 'deploy/azure/modules/log-workspace.bicep'
Assert-True ($mainM -match '(?m)^param deployMonitoring bool = false' -and $mainM -match '(?m)^param alertEmails array = \[\]' -and $mainM -match '(?m)^param alertRulesEnabled bool = true' -and $mainM -match "(?m)^var monitoringOn = deployHosting && deployMonitoring" -and $mainM -match "module monitoring 'modules/monitoring\.bicep' = if \(monitoringOn\)") 'main.bicep: monitoring is opt-in (default off, needs the hosting), alertEmails empty by default (CLD-077, CLD-078)'
Assert-True ($monB -match '(?m)^param alertEmails array = \[\]' -and $monB -match '(?m)^param alertRulesEnabled bool = true' -and $monB -match 'enabled: alertRulesEnabled' -and $monB -match "emailReceivers: \[for \(address, i\) in alertEmails" -and $monB -notmatch "emailAddress: '") 'monitoring.bicep: receivers only from the parameter, empty by default, no literal address, rules disabled by parameter (CLD-078)'
Assert-True ($monB -match "kind: 'web'" -and $monB -match "IngestionMode: 'LogAnalytics'" -and $monB -match 'WorkspaceResourceId: workspaceId' -and $monB -match '(?s)@secure\(\)\s*output connectionString string = appInsights\.properties\.ConnectionString' -and $mainM -notmatch '(?m)^output \w*[cC]onnectionString' -and $mainM -match 'appInsightsConnectionString: monitoring\.\?outputs\.connectionString \?\? ''''') 'monitoring.bicep: workspace-based Application Insights, the connection string a secure output wired to the app, never an output of main.bicep (CLD-077)'
Assert-True ($caM -match "(?m)^param appInsightsConnectionString string = ''" -and $caM -match "(?s)name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'\s*secretRef: 'appinsights-connection'" -and $caM -match 'workspace .Microsoft\.OperationalInsights/workspaces@[0-9-]+. existing' -and $wsB -match 'retentionInDays: 30') 'container-apps.bicep: the connection string is a Container Apps secret referenced by APPLICATIONINSIGHTS_CONNECTION_STRING; the workspace (retention 30 days) is its own module (CLD-004, CLD-077)'
$ruleIds = @([regex]::Matches($monB, "(?m)^    id: '([a-z-]+)'") | ForEach-Object { $_.Groups[1].Value })
$ruleBlocks = @([regex]::Matches($monB, "(?ms)^  \{\r?\n    id: '[a-z-]+'.*?^  \}") | ForEach-Object { $_.Value })
Assert-True ($ruleIds.Count -eq 9 -and $ruleBlocks.Count -eq 9 -and @($ruleIds | Sort-Object -Unique).Count -eq 9 -and (@($ruleIds | Where-Object { $_ -cnotmatch '^[a-z]+(-[a-z]+)*$' }).Count -eq 0)) 'monitoring.bicep: nine rules with unique lower-case ids (resource name mcptasks-<id>)'
$badRules = @($ruleBlocks | Where-Object { $_ -notmatch 'severity: [0-4]\r?\n' -or $_ -notmatch 'description: .*What to do:.*\$\{guide\}' -or $_ -notmatch "query: 'AppMetrics \| where Name == ""mcptasks\.[a-z_.]+""" -or $_ -notmatch "frequency: 'PT\d+M'" -or $_ -notmatch "window: 'PT\d+[MH]'" })
Assert-True ($badRules.Count -eq 0 -and $monB -match "var guide = 'docs/guides/monitoring\.md" -and (Test-Path (Join-Path $repo 'docs/guides/monitoring.md'))) 'every alert rule has a severity, a description that says what to do and names docs/guides/monitoring.md, a query on AppMetrics and its frequency and window (CLD-079)'
Assert-True ($monB -notmatch "query: '[^\r\n]*\b(latest|step|by|on|in|has|contains|matches|and|or|let|set|range|top|take|limit|sort|project|extend|join|union|find|search|parse|order|count|distinct|as|to|from|true|false|null|not)\s=\s") 'no alert query names a computed column with a KQL keyword (Query could not be parsed at deployment)'
Assert-True ($monB -match "name: 'mcptasks-\$\{rule\.id\}'" -and $monB -match 'severity: rule\.severity' -and $monB -match 'scopes: \[\s*workspaceId\s*\]' -and $monB -match 'actionGroups: \[\s*actionGroup\.id\s*\]') 'monitoring.bicep: the rule names, severity, workspace scope and action group are set from the list (CLD-079)'
foreach ($metric in 'fence.events', 'tasks.terminal', 'heartbeat.duration', 'heartbeat.lateness', 'calls.rejected', 'queue.oldest_age', 'db.cleanup_debt', 'db.oldest_xact_age', 'cleaner.backlog') {
    Assert-True ($monB.Contains("mcptasks.$metric")) "monitoring.bicep: an alert on mcptasks.$metric (docs/architecture/12-observability.md 12.1)"
}
Assert-True ((Read-Text 'eng/azure/Invoke-AzureUp.ps1') -match '(?m)^\s*\[switch\]\$DeployMonitoring,' -and (Read-Text 'eng/azure/Invoke-AzureUp.ps1') -match 'alertEmails\s+= @\{ value = @\(\$AlertEmails' -and (Read-Text 'eng/azure/Start-AzureEnv.ps1') -match '(?m)^\s*\[string\[\]\]\$AlertEmails = @\(\),' -and (Read-Text 'eng/azure/Start-AzureEnv.ps1') -match '(?s)\$WithMonitoring -and \$profileName -ne .hosting.\) \{\s*throw') 'Invoke-AzureUp and Start-AzureEnv: opt-in switches, no default receiver, monitoring refused for the database profile'
$pdM = Get-ParityDefinition -Tier sqlserver
Assert-True ($pdM.Monitoring -eq $true -and (Get-ParityDefinition -Tier broker).Monitoring -eq $true -and (Read-Text 'eng/azure/Invoke-AzureParity.ps1') -match 'WithMonitoring = \$def\.Monitoring') 'the parity tier turns monitoring on, the other tiers and profiles keep it off (CLD-080)'
Assert-True (@(Get-EnvRequiredProviders hosting -Monitoring) -contains 'Microsoft.Insights' -and @(Get-EnvRequiredProviders hosting) -notcontains 'Microsoft.Insights') 'providers: Microsoft.Insights only with monitoring'
function global:az { throw 'az must not be called in a dry run' }
$dryUp = (& (Join-Path $PSScriptRoot 'Invoke-AzureUp.ps1') -RunId dev-mon -Location westeurope -Owner me -DeployHosting -DeployMonitoring -Image x -AllowedIpRanges 1.2.3.4 -Database app -DryRun *>&1 | Out-String -Width 400)
Remove-Item -Path 'Function:/az' -ErrorAction SilentlyContinue
Assert-True ($dryUp -match 'monitoring \(CLD-077\).*0 e-mail receiver' -and $dryUp -notmatch 'must not be called') 'the dry run of Up with monitoring names it and has no receiver by default'
$priceMon = $prices.monitoring
Assert-True ($priceMon.alertRulePerMonth -eq 1.5 -and $priceMon.ruleCount -eq $ruleIds.Count -and $priceMon.logIngestionPerGb -eq 2.3) 'prices.json: the monitoring entries match the number of rules (CLD-080)'
$setupMon = Read-Text 'deploy/azure/SETUP.md'
Assert-True ($setupMon -match '(?m)^## 25\. Monitoring' -and $setupMon.Contains('13.50') -and $setupMon -match 'alertEmails' -and $setupMon.Contains('docs/guides/monitoring.md')) 'SETUP.md section 25 describes the monitoring module, its cost and the receivers (CLD-080)'

Write-Host '== load measurement: cells, caps, teardown (CLD-081 to CLD-083)'
. (Join-Path $PSScriptRoot 'LoadMeasureCommon.ps1')
$allCells = ConvertTo-LoadCells -List 'all'
Assert-True ($allCells.Count -eq 8 -and $allCells[0].Name -ceq 'polling:idle' -and $allCells[7].Name -ceq 'broker:50' -and $allCells[3].TasksPerSecond -eq 50 -and $allCells[0].Idle -and $allCells[1].Seconds -eq 180) 'cell list: all = polling and broker x idle, 2, 10, 50, polling first, 180 s'
$twoCells = ConvertTo-LoadCells -List ' broker:50 , polling:idle ' -Seconds 60 -IdleSeconds 30
Assert-True ($twoCells.Count -eq 2 -and $twoCells[0].Mode -ceq 'broker' -and $twoCells[0].Seconds -eq 60 -and $twoCells[1].Seconds -eq 30) 'cell list: order kept, spaces trimmed, seconds per kind'
foreach ($bad in 'polling:5', 'x:idle', 'polling', 'polling:idle,polling:idle', '', ',', 'Polling:idle') {
    Assert-Throws { ConvertTo-LoadCells -List $bad } 'Invalid cell|listed twice|empty' "cell list refuses '$bad'"
}
$c100 = @(ConvertTo-LoadCells -List 'broker:100')
Assert-True ($c100.Count -eq 1 -and $c100[0].TasksPerSecond -eq 100 -and $c100[0].Seconds -eq 180) 'cell list: broker:100 is accepted, 180 s'
$rmJson = '{"value":[{"timeseries":[{"metadatavalues":[{"name":{"value":"podname"},"value":"ca-sample--r1-aaa"}],"data":[{"maximum":120000000.0},{"maximum":250000000.0},{"timeStamp":"x"}]},{"metadatavalues":[{"name":{"value":"podname"},"value":"ca-sample--r1-bbb"}],"data":[{"maximum":1073741824.0}]}]}]}' | ConvertFrom-Json
$rmCpu = @(ConvertTo-ReplicaMetric -Json $rmJson -Metric 'UsageNanoCores'); $rmMem = @(ConvertTo-ReplicaMetric -Json $rmJson -Metric 'WorkingSetBytes')
Assert-True ($rmCpu.Count -eq 2 -and $rmCpu[0].Name -ceq 'ca-sample--r1-aaa' -and $rmCpu[0].Value -eq 0.25 -and $rmMem[1].Value -eq 1024) 'replica metrics: replica name read, nanocores to cores, bytes to MiB'
$cap0 = Get-Date '2026-01-01T10:00:00Z'
Assert-True (-not (Test-LoadCaps -StartedUtc $cap0 -NowUtc $cap0.AddMinutes(30) -MaxMinutes 120 -MaxUsd 3 -Prices $prices -NextSeconds 600).Stop) 'caps: within both caps'
$tc = Test-LoadCaps -StartedUtc $cap0 -NowUtc $cap0.AddMinutes(115) -MaxMinutes 120 -MaxUsd 30 -Prices $prices -NextSeconds 600
Assert-True ($tc.Stop -and $tc.Reason -match 'time cap') 'caps: the time cap stops a cell that does not fit'
$sc = Test-LoadCaps -StartedUtc $cap0 -NowUtc $cap0.AddMinutes(100) -MaxMinutes 600 -MaxUsd 1.0 -Prices $prices -NextSeconds 600
Assert-True ($sc.Stop -and $sc.Reason -match 'spend cap') 'caps: the spend cap stops a cell that would push the estimate over it'
$lc = Get-LoadMeasureCost -Prices $prices -Replicas 4 -Hours 2
Assert-True ($lc.PeriodUsd -gt 0.5 -and $lc.PeriodUsd -lt 3.0 -and $lc.PerHourUsd -gt (Get-LoadMeasureCost -Prices $prices -Replicas 2 -Hours 2).PerHourUsd) 'cost: 4 replicas cost more per hour than 2; two hours stay under the default spend cap'
Assert-True ((Get-LoadCellCost -PerHourUsd 3.6 -Seconds 180) -eq 0.18) 'cost: a cell is its share of the hourly rate'
Assert-True ((Test-DbSaturated -Samples @(10, 96, 97, 99)) -and -not (Test-DbSaturated -Samples @(99, 99, 50)) -and -not (Test-DbSaturated -Samples @(99, 99))) 'database saturation: three samples in a row at 95 % or more'
Assert-True ((Get-StatementType "  `r`nselect 1") -ceq 'SELECT' -and (Get-StatementType 'INSERT INTO t') -ceq 'INSERT' -and (Get-StatementType 'with x as (select 1) select * from x') -ceq 'SELECT' -and (Get-StatementType 'DBCC x') -ceq 'OTHER') 'statement types'
$sd = Get-StatementDelta -Before @([pscustomobject]@{ key = 'a'; executions = 10; cpuUs = 100; text = 'select' }) -After @([pscustomobject]@{ key = 'a'; executions = 15; cpuUs = 300; text = 'select' }, [pscustomobject]@{ key = 'b'; executions = 3; cpuUs = 30; text = 'update t' }, [pscustomobject]@{ key = 'c'; executions = 7; cpuUs = 5; text = 'delete' })
Assert-True ($sd.Total -eq 15 -and $sd.ByType['SELECT'] -eq 5 -and $sd.ByType['UPDATE'] -eq 3 -and $sd.ByType['DELETE'] -eq 7 -and $sd.CpuUs -eq 235) 'statement delta: counts the difference per type, new statements fully'
$ms = Get-MetricSummary ('{"value":[{"timeseries":[{"data":[{"average":1,"maximum":4,"total":10},{"average":3,"maximum":2,"total":5},{"timeStamp":"x"}]}]}]}' | ConvertFrom-Json)
Assert-True ($ms.Points -eq 3 -and $ms.Average -eq 2 -and $ms.Maximum -eq 4 -and $ms.Total -eq 15 -and $null -eq (Get-MetricSummary $null).Average) 'metric summary: average, maximum and total over the points'
# the ledger entry: written first, closed afterwards
$ledgerFx = Join-Path ([IO.Path]::GetTempPath()) ("ledger-" + [guid]::NewGuid().ToString('N') + '.json')
Add-LoadLedgerEntry -Path $ledgerFx -Name 'fx' -HourlyRateUsd 0.55 -StartUtc ([DateTime]::UtcNow)
Assert-True ((Get-Content -Raw $ledgerFx | ConvertFrom-Json).entries[0].endUtc -eq $null) 'ledger: an open entry (no end) is written'
Close-LoadLedgerEntry -Path $ledgerFx -Name 'fx' -EndUtc ([DateTime]::UtcNow)
Assert-True ((@((Get-Content -Raw $ledgerFx | ConvertFrom-Json).entries)[0].endUtc) -and @((Get-Content -Raw $ledgerFx | ConvertFrom-Json).entries).Count -eq 1) 'ledger: closing sets the end of the same entry'
Remove-Item $ledgerFx -ErrorAction SilentlyContinue
# the run with fake steps: whatever happens, Stop runs; the ledger is opened before Start
function New-FakeLoadSteps([System.Collections.ArrayList]$Log, [scriptblock]$OnCell = { param($c) }, [scriptblock]$OnStart = { }, [scriptblock]$OnLedger = { param($p) }) {
    $clock = @{ T = [DateTime]'2026-01-01T10:00:00Z' }
    return @{
        Now = { $clock.T }.GetNewClosure()
        Ledger = { param($Phase) $null = $Log.Add("ledger-$Phase"); & $OnLedger $Phase }.GetNewClosure()
        Start = { $null = $Log.Add('start'); & $OnStart }.GetNewClosure()
        SetMode = { param($Mode) $null = $Log.Add("mode-$Mode") }.GetNewClosure()
        RunCell = { param($Cell) $null = $Log.Add("cell-$($Cell.Name)"); $clock.T = $clock.T.AddMinutes(10); & $OnCell $Cell
            [pscustomobject]@{ Cell = $Cell.Name; Aborted = $false; AbortReason = '' } }.GetNewClosure()
        Collect = { param($Results) $null = $Log.Add("collect-$(@($Results).Count)") }.GetNewClosure()
        Stop = { $null = $Log.Add('stop'); return 0 }.GetNewClosure()
    }
}
$fxCells = ConvertTo-LoadCells -List 'polling:idle,polling:2,broker:2'
$log1 = New-Object System.Collections.ArrayList
$run1 = Invoke-LoadMeasureRun -Cells $fxCells -Steps (New-FakeLoadSteps $log1) -MaxMinutes 600 -MaxUsd 50 -Prices $prices
Assert-True (($log1 -join ',') -ceq 'ledger-open,start,mode-polling,cell-polling:idle,cell-polling:2,mode-broker,cell-broker:2,collect-3,stop,ledger-close' -and -not $run1.Failed -and $run1.TeardownExit -eq 0) 'run: ledger first, then start, one mode switch per mode, collect, always stop, ledger closed'
$log2 = New-Object System.Collections.ArrayList
$run2 = Invoke-LoadMeasureRun -Cells $fxCells -Steps (New-FakeLoadSteps $log2 -OnCell { param($c) if ($c.Name -ceq 'polling:2') { throw 'boom in a cell' } }) -MaxMinutes 600 -MaxUsd 50 -Prices $prices 6>$null
Assert-True ($run2.Failed -and $run2.Reason -match 'boom' -and ($log2 -join ',') -ceq 'ledger-open,start,mode-polling,cell-polling:idle,cell-polling:2,stop,ledger-close') 'run: an error in a cell still tears the environment down and closes the ledger'
$log3 = New-Object System.Collections.ArrayList
$run3 = Invoke-LoadMeasureRun -Cells $fxCells -Steps (New-FakeLoadSteps $log3 -OnStart { throw 'start failed half way' }) -MaxMinutes 600 -MaxUsd 50 -Prices $prices 6>$null
Assert-True ($run3.Failed -and ($log3 -join ',') -ceq 'ledger-open,start,stop,ledger-close') 'run: a Start that fails half way is torn down too (it may have created resources)'
$log4 = New-Object System.Collections.ArrayList
$threw = $false
try { Invoke-LoadMeasureRun -Cells $fxCells -Steps (New-FakeLoadSteps $log4 -OnLedger { param($p) if ($p -eq 'open') { throw 'ledger not writable' } }) -MaxMinutes 600 -MaxUsd 50 -Prices $prices } catch { $threw = $true }
Assert-True ($threw -and ($log4 -join ',') -ceq 'ledger-open') 'run: no ledger entry, no environment (the run is refused before Start)'
$log5 = New-Object System.Collections.ArrayList
$run5 = Invoke-LoadMeasureRun -Cells $fxCells -Steps (New-FakeLoadSteps $log5) -MaxMinutes 22 -MaxUsd 50 -Prices $prices -ReserveSeconds 0
Assert-True ($run5.Skipped.Count -ge 1 -and $run5.Reason -match 'time cap' -and ($log5 -join ',') -match 'collect' -and ($log5 -join ',') -match 'stop,ledger-close$') 'run: a cap that is reached skips the remaining cells, collects what ran and tears down'
$log6 = New-Object System.Collections.ArrayList
$steps6 = New-FakeLoadSteps $log6
$steps6.RunCell = { param($Cell) $null = $log6.Add("cell-$($Cell.Name)"); [pscustomobject]@{ Cell = $Cell.Name; Aborted = ($Cell.Name -ceq 'polling:2'); AbortReason = 'more than 20 % of the tasks were in error' } }.GetNewClosure()
$run6 = Invoke-LoadMeasureRun -Cells $fxCells -Steps $steps6 -MaxMinutes 600 -MaxUsd 50 -Prices $prices
Assert-True ($run6.Skipped -contains 'broker:2' -and $run6.Reason -match 'polling:2 stopped' -and ($log6 -join ',') -match 'stop,ledger-close$') 'run: a stopped cell (errors or saturation) ends the measurement and is reported'
$md = Format-LoadResults -Meta ([pscustomobject]@{ Name = 'x'; Location = 'l'; Started = 's'; Commit = 'c'; Replicas = 4; Sku = 'S2'; Seconds = 180; EstimateUsd = 1.3; PerHourUsd = 0.55; TeardownExit = 0; Reason = '' }) -Results @([pscustomobject]@{ Cell = 'polling:idle'; Summary = $null; Aborted = $false; PerReplica = @(); StatementTypes = $null }) -Skipped @('broker:50')
Assert-True ($md -match '## Cells' -and $md -match 'polling:idle' -and $md -match 'broker:50 \| not run' -and $md -notmatch 'docs/tmp') 'results document: setup, cells, skipped cells'
# the script itself
$lmScript = Join-Path $PSScriptRoot 'Invoke-AzureLoadMeasure.ps1'
$errs = $null; $toks = $null
foreach ($sf in $lmScript, (Join-Path $PSScriptRoot 'LoadMeasureCommon.ps1')) { [void][Management.Automation.Language.Parser]::ParseFile($sf, [ref]$toks, [ref]$errs); Assert-True (@($errs).Count -eq 0) "$(Split-Path $sf -Leaf) parses" }
$lmLedger = Join-Path ([IO.Path]::GetTempPath()) ("ledger-" + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.json')
function global:az { throw 'az must not be called' }
Assert-Throws { & $lmScript -Location westeurope -LedgerPath $lmLedger } 'without -Yes' 'the runner refuses to start without -Yes'
Assert-Throws { & $lmScript -Location westeurope -Cells 'polling:7' -DryRun } 'Invalid cell' 'the runner refuses an invalid cell list'
Assert-Throws { & $lmScript -Location westeurope -MaxUsd 0.6 -DryRun } 'above the spend cap' 'the runner refuses when the estimate for the time cap is above the spend cap'
Assert-Throws { & $lmScript -Location westeurope -MaxMinutes 30 -DryRun } 'above the time cap|time cap of' 'the runner refuses when the cells do not fit the time cap'
Assert-Throws { & $lmScript -Location westeurope -Replicas 0 -DryRun } 'Replicas' 'the runner validates -Replicas'
Assert-Throws { & $lmScript -Location westeurope -Seconds 5 -DryRun } 'Seconds' 'the runner validates -Seconds'
Assert-True (-not (Test-Path -LiteralPath $lmLedger)) 'a refused run writes no ledger entry and creates nothing'
function global:az { throw 'az must not be called in a dry run' }
$dryLm = (& $lmScript -Location westeurope -Name t-load-test01 -Cells 'polling:idle,broker:10' -LedgerPath $lmLedger -DryRun *>&1 | Out-String -Width 4096)
Remove-Item -Path 'Function:/az' -ErrorAction SilentlyContinue
$iLedger = $dryLm.IndexOf('written BEFORE anything is created'); $iStart = $dryLm.IndexOf('== 1. create the environment'); $iStop = $dryLm.IndexOf('== teardown: Stop-AzureEnv.ps1')
Assert-True ($dryLm -notmatch 'must not be called' -and $dryLm -match 'dry run done' -and $iLedger -ge 0 -and $iStart -gt $iLedger -and $iStop -gt $iStart -and $dryLm -match 'az group delete --name rg-mcptasks-dev-t-load-test01' -and $dryLm -match '--remove-env-vars ServiceBus__Namespace' -and $dryLm -match '--set-env-vars ServiceBus__Namespace=' -and $dryLm -match '--min-replicas 4 --max-replicas 4' -and -not (Test-Path -LiteralPath $lmLedger)) 'dry run: ledger before the environment, mode switch, replicas, teardown last; no az command run, no ledger file'
Assert-True ($dryLm -notmatch 'Password=' -and $dryLm -notmatch '[A-Za-z0-9]{32}') 'dry run output holds no credential'
$lmText = Read-Text 'eng/azure/Invoke-AzureLoadMeasure.ps1'; $lmCommon = Read-Text 'eng/azure/LoadMeasureCommon.ps1'
Assert-True ($lmCommon -match '(?s)finally \{\s*if \(\$started\) \{ \$teardown = \[int\]@\(& \$Steps\.Stop\)\[-1\] \}\s*& \$Steps\.Ledger ''close''' -and $lmCommon -match "(?s)& \`$Steps\.Ledger 'open'.*?try \{.*?& \`$Steps\.Start" -and $lmText -match 'Stop-AzureEnv\.ps1" -Name \$Name -Yes' -and $lmText -match 'if \(-not \$DryRun -and -not \$Yes\) \{ throw') 'runner text: the teardown is in finally, the ledger opens before Start, -Yes is required'
Assert-True ($lmText -notmatch 'Write-Host[^\r\n]*\$ctx\.Conn' -and $lmText -notmatch 'adminPassword' -and $lmText -match "\`$ctx\.Conn = ''" -and $lmText -notmatch 'local-scripts/measure' -and $lmText -notmatch 'docs/tmp' -and $lmCommon -notmatch 'docs/tmp') 'runner text: the connection string is never printed and is cleared, no reference to private folders'
Assert-True ($lmText -match 'Get-ConnectionStringPassword' -and $lmText -match 'TestResults/azure-load-measure') 'runner text: SQL errors mask the password; raw files go under the gitignored TestResults folder'
. (Join-Path $PSScriptRoot 'LoadMeasureCommon.ps1')
$rcWarn = "WARNING: The behavior of this command has been altered by the following extension: containerapp"
Assert-True ((ConvertTo-ReplicaCount -Output "4`n") -eq 4 -and (ConvertTo-ReplicaCount -Output "4`r`n") -eq 4 -and (ConvertTo-ReplicaCount -Output @($rcWarn, '4')) -eq 4) 'replica count: a bare number, with CRLF, with a warning line'
$rcNames = @('ca-sample--0000002-aaa-bbb', 'ca-sample--0000002-ccc-ddd', 'ca-sample--0000001-eee-fff')
Assert-True ((ConvertTo-ReplicaCount -Output (($rcWarn + "`r`n" + ($rcNames -join "`r`n") + "`r`n"))) -eq 3 -and (ConvertTo-ReplicaCount -Output (@($rcWarn) + $rcNames)) -eq 3 -and (ConvertTo-ReplicaCount -Output $rcNames -Revision 'ca-sample--0000002') -eq 2 -and (ConvertTo-ReplicaCount -Output '') -eq 0) 'replica count: names parsed from a string or an array, warning ignored, only the latest revision counted, empty is 0'
$rcWait = Read-Text 'eng/azure/Invoke-AzureLoadMeasure.ps1'
Assert-True ($rcWait -match 'ConvertTo-ReplicaCount' -and $rcWait -match 'Last replica count' -and $rcWait -match 'Last /health/ready') 'the replica wait parses the count and names what it last saw on timeout'
$pyExe = Find-WorkingPython
if ($pyExe) {
    $pyOut = & $pyExe -I -c "import ast,sys; ast.parse(open(sys.argv[1], encoding='utf-8').read())" (Join-Path $PSScriptRoot 'Measure-LoadClient.py') 2>&1 | Out-String
    Assert-True ($LASTEXITCODE -eq 0) "Measure-LoadClient.py parses ($($pyOut.Trim()))"
}
else { Write-Host '  skip Python not found: Measure-LoadClient.py was not parsed' }
$pyText = Read-Text 'eng/azure/Measure-LoadClient.py'
Assert-True ($pyText -match 'X-Sample-Owner' -and $pyText -notmatch '(?i)authorization|bearer|password|secret' -and $pyText -match 'sys\.exit\(main\(\)\)') 'load client: owner header only, no credential handling'
Assert-True ($pyText -match '"owner"\]' -and $pyText -match 'owner=owner') 'load client: tasks.csv has an owner column'
$rc = @(ConvertTo-LoadCells -List 'broker:idle@8,polling:2@4,polling:10' -DefaultReplicas 3)
Assert-True ($rc[0].Replicas -eq 8 -and $rc[0].Idle -and $rc[0].Rate -ceq 'idle' -and $rc[1].Replicas -eq 4 -and $rc[1].Rate -ceq '2' -and $rc[2].Replicas -eq 3 -and $rc[0].Name -ceq 'broker:idle@8') 'cell list: @N sets the replicas of a cell, default from -Replicas'
foreach ($bad in 'broker:2@0', 'broker:2@11', 'broker:2@', 'broker:2@x') { Assert-Throws { ConvertTo-LoadCells -List $bad } 'Invalid cell' "cell list refuses '$bad'" }
Assert-True ((Get-LoadSwitchCount -Cells $rc -InitialReplicas 3) -eq 3 -and (Get-LoadSwitchCount -Cells @(ConvertTo-LoadCells -List 'polling:idle,polling:2') -InitialReplicas 4) -eq 1) 'switch count: the first cell and every change of mode or replicas'
Assert-True ((Test-InstancesSettled -Alive 4 -Active 4 -Expected 4 -Ready $true) -and -not (Test-InstancesSettled -Alive 4 -Active 8 -Expected 4 -Ready $true) -and -not (Test-InstancesSettled -Alive 8 -Active 8 -Expected 4 -Ready $true) -and -not (Test-InstancesSettled -Alive 2 -Active 4 -Expected 4 -Ready $true) -and -not (Test-InstancesSettled -Alive 4 -Active 4 -Expected 4 -Ready $false)) 'settled: alive = active = expected and ready (12 active with 8 alive is not settled)'
Assert-True ((Test-CellInstances -Expected 4 -AliveStart 4 -AliveEnd 4) -eq '' -and (Test-CellInstances -Expected 4 -AliveStart 8 -AliveEnd 4) -match 'start: 8, expected 4' -and (Test-CellInstances -Expected 4 -AliveStart 4 -AliveEnd 3) -match 'end: 3' -and (Test-CellInstances -Expected 4 -AliveStart $null -AliveEnd $null) -eq '') 'cell validity: alive at start and end must equal the replica count'
$hbB = @([pscustomobject]@{ key = 'h'; executions = 100; cpuUs = 1; text = 'UPDATE mcptasks.instances SET lease' }, [pscustomobject]@{ key = 'u'; executions = 5; cpuUs = 1; text = 'update mcptasks.tasks set' })
$hbA = @([pscustomobject]@{ key = 'h'; executions = 220; cpuUs = 1; text = 'UPDATE mcptasks.instances SET lease' }, [pscustomobject]@{ key = 'u'; executions = 50; cpuUs = 1; text = 'update mcptasks.tasks set' })
Assert-True ((Get-HeartbeatStatementCount -Before $hbB -After $hbA) -eq 120) 'heartbeat statements: only updates of the instances table'
Assert-True ((Get-LogLineTime -Line '2026-12-21T15:58:49.017Z tool_ended x' -Fallback '2026-12-21T15:58:49.700Z') -eq [DateTimeOffset]::Parse('2026-12-21T15:58:49.017Z').ToUnixTimeMilliseconds() / 1000.0 -and (Get-LogLineTime -Line 'no stamp' -Fallback '2026-12-21T15:58:49.700Z') -eq [DateTimeOffset]::Parse('2026-12-21T15:58:49.700Z').ToUnixTimeMilliseconds() / 1000.0) 'log time: the stamp at the start of the line, else TimeGenerated'
$cTasks = @(
    [pscustomobject]@{ kind = 'cancel'; owner = 'lm1-0'; c_sent = '1000.000' }, [pscustomobject]@{ kind = 'cancel'; owner = 'lm1-10'; c_sent = '1000.500' },
    [pscustomobject]@{ kind = 'cancel'; owner = 'lm1-20'; c_sent = '1001.000' }, [pscustomobject]@{ kind = 'cancel'; owner = 'lm1-30'; c_sent = '1002.000' },
    [pscustomobject]@{ kind = 'plain'; owner = 'lm1-2'; c_sent = '' })
$epoch = [DateTimeOffset]::FromUnixTimeSeconds(1000)
$cLog = @(
    [pscustomobject]@{ TimeGenerated = $epoch.AddMilliseconds(800).ToString('o'); Log_s = ($epoch.AddMilliseconds(100).UtcDateTime.ToString('yyyy-MM-ddTHH:mm:ss.fffZ') + ' tool_ended tool=sleep marker=lm1-0 instance=a outcome=cancelled') },
    [pscustomobject]@{ TimeGenerated = $epoch.AddMilliseconds(1600).ToString('o'); Log_s = ($epoch.AddMilliseconds(900).UtcDateTime.ToString('yyyy-MM-ddTHH:mm:ss.fffZ') + ' tool_ended tool=sleep marker=lm1-10 instance=b outcome=cancelled') },
    [pscustomobject]@{ TimeGenerated = $epoch.AddMilliseconds(5000).ToString('o'); Log_s = 'tool_ended tool=sleep marker=lm1-10 instance=b outcome=cancelled' },
    [pscustomobject]@{ TimeGenerated = $epoch.AddMilliseconds(2000).ToString('o'); Log_s = 'tool_ended tool=sleep marker=lm1-20 instance=c outcome=cancelled' },
    [pscustomobject]@{ TimeGenerated = $epoch.AddMilliseconds(2000).ToString('o'); Log_s = 'tool_ended tool=sleep marker=lm1-2 instance=c outcome=cancelled' },
    [pscustomobject]@{ TimeGenerated = $epoch.AddMilliseconds(2000).ToString('o'); Log_s = 'tool_ended tool=sleep marker=lm1-30 instance=c outcome=completed' })
$cs = Get-CancelSeenStats -Tasks $cTasks -LogRows $cLog
Assert-True ($cs.Cancels -eq 4 -and $cs.Matched -eq 3 -and $cs.Median -eq 400 -and $cs.P90 -eq 1000 -and $cs.Max -eq 1000) "cancel seen: join by owner, first line per owner, only cancelled, plain tasks ignored (got $($cs.Matched) $($cs.Median) $($cs.P90) $($cs.Max))"
Assert-True ($null -eq (Get-CancelSeenStats -Tasks $cTasks -LogRows @()).Median -and (Get-CancelSeenStats -Tasks $cTasks -LogRows @()).Matched -eq 0) 'cancel seen: no log lines, no figures'
$mdR = Format-LoadResults -Meta ([pscustomobject]@{ Name = 'x'; Location = 'l'; Started = 's'; Commit = 'c'; Replicas = 4; Sku = 'S2'; Seconds = 180; EstimateUsd = 1; PerHourUsd = 0.5; TeardownExit = 0; Reason = '' }) -Results @([pscustomobject]@{ Cell = 'broker:idle@8'; Replicas = 8; SwitchWaitSeconds = 215; CancelSeen = $cs; Summary = $null; Aborted = $false; PerReplica = @(); StatementTypes = $null })
Assert-True ($mdR -match '\| Replicas \|' -and $mdR -match 'broker:idle@8 \| 8 \| 215 \|' -and $mdR -match '400 / 1000 / 1000 \(3 of 4\)' -and $mdR -match 'not synchronised') 'results document: replicas, switch wait, cancel seen and the clock note'
$swLog = New-Object System.Collections.ArrayList
$swSteps = New-FakeLoadSteps $swLog
$swSteps.SetMode = { param($Mode, $Reps) $null = $swLog.Add("mode-$Mode@$Reps"); 42 }.GetNewClosure()
$swRun = Invoke-LoadMeasureRun -Cells @(ConvertTo-LoadCells -List 'polling:idle,polling:2@8,polling:10@8,broker:2@8') -Steps $swSteps -MaxMinutes 600 -MaxUsd 50 -Prices $prices
Assert-True (($swLog -join ',') -ceq 'ledger-open,start,mode-polling@4,cell-polling:idle,mode-polling@8,cell-polling:2@8,cell-polling:10@8,mode-broker@8,cell-broker:2@8,collect-4,stop,ledger-close' -and $swRun.Results[1].SwitchWaitSeconds -eq 42 -and $null -eq $swRun.Results[2].SwitchWaitSeconds) 'run: a change of replica count or mode is a switch whose wait is recorded; no change, no switch'
$lmRun = Read-Text 'eng/azure/Invoke-AzureLoadMeasure.ps1'
Assert-True ($lmRun -match 'Wait-LoadOldReplicasGone' -and $lmRun -match 'mcptasks\.instances' -and $lmRun -match 'DATEADD\(second, 60' -and $lmRun -match 'AddMinutes\(10\)' -and $lmRun -match '-ge 2' -and $lmRun -match 'old instances alive is invalid') 'runner text: after a switch it waits (cap 10 min) on the instance table until alive = active = expected'
$specLm = Read-Text 'docs/specs/cloud.md'; $setupLm = Read-Text 'deploy/azure/SETUP.md'
Assert-True ($specLm -match '\| CLD-081 \|' -and $specLm -match '\| CLD-082 \|' -and $specLm -match '\| CLD-083 \|' -and $setupLm -match '(?m)^## 26\. Load measurement' -and $setupLm -match 'Invoke-AzureLoadMeasure\.ps1' -and $setupLm -match '-MaxUsd' -and $setupLm -match '-MaxMinutes') 'the spec has CLD-081 to CLD-083 and SETUP.md section 26 describes the runner and its caps'
Remove-Item -LiteralPath $lmLedger -ErrorAction SilentlyContinue

Write-Host '== scale-to-zero profile (CLD-084 to CLD-092)'
$caz = Read-Text 'deploy/azure/modules/container-apps.bicep'
$mainz = Read-Text 'deploy/azure/main.bicep'
$stq = Read-Text 'deploy/azure/modules/storage-queue.bicep'
$sqlz = Read-Text 'deploy/azure/modules/sql-databases.bicep'
# main.bicep: opt-in parameter, default false, the queue module and the replicas
Assert-True ($mainz -match '(?m)^param scaleToZero bool = false' -and $mainz -match '(?m)^var scaleToZeroOn = deployHosting && scaleToZero' -and $mainz -match "module busyQueue 'modules/storage-queue\.bicep' = if \(scaleToZeroOn\)" -and $mainz -match '(?m)^param maxReplicas int = 4') 'main.bicep: scaleToZero is opt-in (default false, needs the hosting), maxReplicas defaults to 4, the queue module only with it'
Assert-True ($caz -match '(?m)^param scaleToZero bool = false' -and $caz -match "(?m)^param busyQueueName string = 'busy'" -and $caz -match '(?m)^param busyStorageAccountName string' -and $caz -match '(?m)^@minValue\(1\)\s*\r?\nparam maxReplicas int = 4' -and $caz -match 'more than one replica') 'container-apps: scaleToZero default false, busy account and queue parameters, maxReplicas with the caveat'
# the rules
Assert-True ($caz -match "(?s)name: 'http'\s*http: \{\s*metadata: \{\s*concurrentRequests: '10'") 'scale rules: an explicit HTTP rule with 10 concurrent requests (a custom rule removes the implied one)'
Assert-True ($caz -match "(?s)name: 'busy-marker'\s*azureQueue: \{\s*accountName: busyStorageAccountName\s*queueName: busyQueueName\s*queueLength: 5\s*identity: identityResourceId") 'scale rules: the queue rule (azureQueue) on the busy account and queue, queueLength 5, with the identity of the app'
Assert-True ($caz -match '(?s)var mssqlRules = \(enableQueueScaling && !scaleToZero\) \?' -and $caz -match "\(enableQueueScaling && !scaleToZero\) \? \[\s*\{\s*name: 'scaler-connection'" -and $caz -match 'rules: concat\(mssqlRules, scaleToZeroRules\)') 'the mssql rule and its secret exist only without scaleToZero (it would keep the database awake)'
Assert-True (($caz -notmatch '(?m)^\s+identity: identityResourceId') -or $caz -match "resource app 'Microsoft\.App/containerApps@2025-01-01'") 'the app resource uses API 2025-01-01 whenever a scale rule has an identity (2024-03-01 rejects it)'
Assert-True ($caz -match "resource app 'Microsoft\.App/containerApps@2025-01-01'" -and $caz -match "resource migrate 'Microsoft\.App/jobs@2024-03-01'" -and $caz -match "managedEnvironments@2024-03-01") 'only the app resource is on 2025-01-01; the environment and the job stay on 2024-03-01'
$szRulesText = [regex]::Match($caz, '(?s)var scaleToZeroRules = .*?\r?\n\] : \[\]').Value
Assert-True (([regex]::Matches($caz, "type: 'mssql'")).Count -eq 1 -and $szRulesText.Length -gt 100 -and $szRulesText -notmatch 'mssql' -and $szRulesText -notmatch 'custom') 'the mssql rule is defined once, in mssqlRules, never in the scale-to-zero rules'
Assert-True ($caz -match 'minReplicas: scaleToZero \? 0 : minReplicas' -and $caz -match 'maxReplicas: maxReplicas') 'replicas: minReplicas 0 with scaleToZero, maxReplicas passed through'
Assert-True ($caz -match 'failureThreshold: scaleToZero \? 60 : 30' -and $caz -match "(?s)type: 'Startup'.*?periodSeconds: 5") 'the startup probe is 60 x 5 s = 300 s with scaleToZero, 30 otherwise'
Assert-True ($caz -match 'terminationGracePeriodSeconds: terminationGracePeriodSeconds' -and $caz -match 'param terminationGracePeriodSeconds int = 330') 'the termination grace period is untouched (330)'
# the settings: serving container only
Assert-True ($caz -match "(?s)var scaleToZeroEnv = scaleToZero \? \[.*?'Sample__BusyMarker__StorageAccount'.*?busyStorageAccountName.*?'Sample__BusyMarker__QueueName'.*?busyQueueName.*?'Sample__DatabaseWaitSeconds'\s*value: '120'" -and $caz -match '\], monitoringEnv, scaleToZeroEnv\)' -and ([regex]::Matches($caz, 'scaleToZeroEnv')).Count -eq 2) 'the busy marker and the database wait (120) go to the serving container only, not to the migrate job'
Assert-True ($caz -match '(?m)^var azureIdentityEnv = \(!empty\(serviceBusNamespace\) \|\| scaleToZero\)') 'Sample__ManagedIdentityClientId is also set with scaleToZero (app and job)'
# defaults unchanged
Assert-True ($caz -match "(?s)name: 'queued-tasks'\s*custom: \{\s*type: 'mssql'") 'the mssql rule stays available without scaleToZero'
# the Storage account
Assert-True ($stq -match "kind: 'StorageV2'" -and $stq -match "name: 'Standard_LRS'" -and $stq -match 'allowSharedKeyAccess: false' -and $stq -match "minimumTlsVersion: 'TLS1_2'" -and $stq -match 'allowBlobPublicAccess: false' -and $stq -match 'supportsHttpsTrafficOnly: true') 'storage-queue: StorageV2, Standard_LRS, shared key off, TLS 1.2, no public blob access, https only'
Assert-True ($stq -match 'queueServices@' -and $stq -match "param queueName string = 'busy'" -and $stq -match 'queueServices/queues@' -and $stq -match '(?m)^\s+tags: tags') 'storage-queue: the queue service and the queue busy, the account carries the tags'
Assert-True ($stq -match '974c5e8b-45b9-4653-ba55-5b416a2d0dcb' -and $stq -notmatch 'c6a89b2d-59bc-44d0-9896-0f6e12d7b80a' -and $stq -notmatch '19e7f393-937e-4f77-808e-94535e297925' -and ([regex]::Matches($stq, "Microsoft\.Authorization/roleAssignments@")).Count -eq 1 -and $stq -match 'scope: account' -and $stq -match "principalType: 'ServicePrincipal'" -and $stq -match 'guid\(account\.id, principalId,') 'storage-queue: ONE role, Storage Queue Data Contributor, for the identity at the account scope'
# the database
Assert-True ($sqlz -match '(?m)^param serverless bool = false' -and $sqlz -match "'GP_S_Gen5_1'" -and $sqlz -match "tier: 'GeneralPurpose'" -and $sqlz -match "family: 'Gen5'" -and $sqlz -match 'capacity: 1' -and $sqlz -match 'autoPauseDelay: 15' -and $sqlz -match "minCapacity: json\('0\.5'\)" -and $sqlz -match "requestedBackupStorageRedundancy: 'Local'" -and $sqlz -match 'zoneRedundant: false') 'sql-databases: serverless GP_S_Gen5_1, auto-pause 15, minimum 0.5 vCore, local backups, no zone redundancy'
Assert-True ($sqlz -match "(?s)\} : \{\s*name: sku\s*tier: 'Standard'" -and $sqlz -match "(?s)@allowed\(\[\s*'S0'\s*'S1'\s*'S2'\s*\]\)\s*param sku string = 'S1'" -and $sqlz -match 'maxSizeBytes: maxSizeBytes') 'sql-databases: with serverless false the DTU sku, the allowed list and the size are as before'
Assert-True ((Read-Text 'eng/azure/New-RunDatabase.ps1') -match '\[switch\]\$Serverless' -and (Read-Text 'eng/azure/New-RunDatabase.ps1') -match 'serverless\s+= @\{ value = \[bool\]\$Serverless \}') 'New-RunDatabase: -Serverless passes the parameter serverless'
# names
$saN = (Get-RunNames 'dev-dev1').StorageAccount
Assert-True ($saN -cmatch '^[a-z0-9]{3,24}$' -and $saN -cmatch '^stmt[0-9a-f]{16}$' -and $saN.Length -eq 20 -and $saN -ceq (Get-StorageAccountName 'dev-dev1')) 'storage account name: stmt + 16 hex, 20 characters, lowercase letters and digits'
Assert-True ($saN -cne (Get-StorageAccountName 'dev-dev2') -and (Get-StorageAccountName ('a' * 24)) -cmatch '^[a-z0-9]{3,24}$') 'storage account name differs per run and is valid for the longest run ID'
Assert-True ((Get-StorageAccountName 'dev-dev1') -cne ('stmt' + (Get-RunHashSuffix 'dev-dev1' 'servicebus'))) 'the storage account name is derived with its own purpose'
# the profile in the helpers
$szDb = @(Get-EnvDatabaseNames -ProfileName scale-to-zero -Databases 1)
Assert-True ($szDb.Count -eq 1 -and $szDb[0] -ceq 'app') 'scale-to-zero: the only database is app'
Assert-Throws { Get-EnvDatabaseNames -ProfileName scale-to-zero -Databases 2 } 'only the serverless database app' 'scale-to-zero refuses -Databases other than the default'
$provSz = @(Get-EnvRequiredProviders scale-to-zero -Registry)
Assert-True (($provSz -contains 'Microsoft.Storage') -and ($provSz -contains 'Microsoft.App') -and ($provSz -contains 'Microsoft.KeyVault') -and @(Get-EnvRequiredProviders hosting) -notcontains 'Microsoft.Storage') 'providers: Microsoft.Storage only with the scale-to-zero profile (plus the hosting ones)'
Assert-True ((Get-PermissionAdvice -Roles @('Contributor') -ProfileName scale-to-zero).Level -eq 'warn' -and (Get-PermissionAdvice -Roles @('Owner') -ProfileName scale-to-zero).Level -eq 'ok') 'scale-to-zero needs a role that writes role assignments, like hosting'
# the estimate
Assert-True ($prices.sqlServerless.vcoreHourGen5 -eq 0.521758 -and $prices.sqlServerless.minVcores -eq 0.5 -and $prices.sqlServerless.storagePerGbMonth -eq 0.115 -and $prices.sqlServerless.note -match 'only while the database is active') 'prices.json: serverless 0.521758 USD per vCore-hour, 0.5 vCore, 0.115 USD per GB and month, with the note'
$planSz = Get-EnvPlan -Name dev1 -ProfileName scale-to-zero -Databases 1 -Sku S1 -ExpiresHours 8 -Prices $prices
$planSzR = Get-EnvPlan -Name dev1 -ProfileName scale-to-zero -Databases 1 -Sku S1 -ExpiresHours 8 -Prices $prices -Registry
Write-Host ("       scale-to-zero: {0} USD per active hour, {1} USD for 8 h, idle {2} USD per month (with registry {3} USD per month)" -f $planSz.Cost.PerHourUsd, $planSz.Cost.PeriodUsd, $planSz.IdleMonthUsd, $planSzR.IdleMonthUsd)
Assert-True ([math]::Abs($planSz.Cost.PerHourUsd - (0.5 * 0.521758 + 0.5 * 0.000024 * 3600 + 1 * 0.000003 * 3600)) -lt 0.0006) "scale-to-zero estimate per active hour: 0.5 vCore x 0.521758 plus ONE replica (0.3149; $($planSz.Cost.PerHourUsd))"
Assert-True (@($planSz.Cost.Lines | Where-Object { $_.Item -like 'database app serverless*' }).Count -eq 1 -and @($planSz.Cost.Lines | Where-Object { $_.Item -like 'database app S? x*' }).Count -eq 0) 'the serverless database has its own estimate line (not a DTU line)'
Assert-True ([math]::Abs($planSz.IdleMonthUsd - 0.23) -lt 0.0001 -and [math]::Abs($planSzR.IdleMonthUsd - (0.23 + 30 * 0.167)) -lt 0.0001) 'idle per month: 2 GB x 0.115 = 0.23 USD, plus 30 registry days with the registry'
Assert-True ($null -eq $planHost.IdleMonthUsd -and $null -eq $planDb.IdleMonthUsd) 'only the scale-to-zero plan has an idle figure'
Assert-True ([math]::Abs($planHost.Cost.PerHourUsd - 0.1886) -lt 0.0005 -and [math]::Abs($planDb.Cost.PerHourUsd - 0.0403) -lt 0.0005) 'the other profiles estimate as before'
$planSzTxt = (Format-EnvPlan -Plan $planSz -Location westeurope) -join "`n"
Assert-True ($planSzTxt -match 'profile: scale-to-zero' -and $planSzTxt -match 'serverless GP_S_Gen5_1, auto-pause after 15 min, minimum 0\.5 vCore' -and $planSzTxt -match "queue 'busy'" -and $planSzTxt -match 'scales to zero' -and $planSzTxt -match 'IDLE PER MONTH : about 0\.23 USD' -and $planSzTxt -match 'estimate' -and $planSzTxt -match 'ESTIMATED COST') 'the plan names the profile, the serverless database, the queue, the zero scale and an idle figure per month'
Assert-True ($planSz.Names.StorageAccount -cmatch '^stmt[0-9a-f]{16}$' -and $planSzTxt.Contains($planSz.Names.StorageAccount)) 'the plan names the storage account'
$rowSz = Get-EnvRow -Group ([pscustomobject]@{ name = 'rg-mcptasks-dev-dev1'; location = 'x'; tags = [pscustomobject]@{ 'env-name' = 'dev1'; 'env-profile' = 'scale-to-zero'; 'env-databases' = '0'; 'env-sku' = 'S1'; created = '2026-12-04T10:00:00Z'; expires = '2026-12-04T18:00:00Z' } }) -Now ([datetime]::Parse('2026-12-04T12:00:00Z', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal)) -Prices $prices
Assert-True ($rowSz.CostSoFarUsd -gt 0.6) 'Show estimates the cost so far of a scale-to-zero environment (serverless database, one replica)'
# the scripts: refusals and the dry run
function global:az { throw 'az must not be called in a dry run' }
Assert-Throws { & $startScript -Name dev1 -Location westeurope -Profile scale-to-zero -WithBoard -DryRun } 'keep the serverless database awake.*Nothing was created' 'scale-to-zero refuses -WithBoard (the board keeps the database awake)'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -Profile scale-to-zero -WithMonitoring -DryRun } 'fixed monthly costs.*Nothing was created' 'scale-to-zero refuses -WithMonitoring'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -Profile scale-to-zero -WithServiceBus -DryRun } 'billed per hour.*Nothing was created' 'scale-to-zero refuses -WithServiceBus'
Assert-Throws { & $startScript -Name dev1 -Location westeurope -Profile scale-to-zero -Databases 3 -DryRun } 'only the serverless database app' 'scale-to-zero refuses -Databases 3'
Assert-Throws { & (Join-Path $PSScriptRoot 'Invoke-AzureUp.ps1') -RunId t1 -Location westeurope -Owner x -DeployHosting -ScaleToZero -EnableQueueScaling -Image x -AllowedIpRanges 1.2.3.4 -Database app -DryRun } 'EnableQueueScaling is refused.*Nothing was created' 'Invoke-AzureUp refuses -EnableQueueScaling with -ScaleToZero'
Assert-Throws { & (Join-Path $PSScriptRoot 'Invoke-AzureUp.ps1') -RunId t1 -Location westeurope -Owner x -ScaleToZero -DryRun } 'needs -DeployHosting' 'Invoke-AzureUp refuses -ScaleToZero without the hosting'
$drySz = (& $startScript -Name dev1 -Location westeurope -Profile scale-to-zero -DryRun *>&1 | Out-String -Width 400)
$drySzImg = (& $startScript -Name dev1 -Location westeurope -Profile scale-to-zero -Image 'ghcr.io/example/img:1' -DryRun *>&1 | Out-String -Width 400)
Remove-Item -Path 'Function:/az' -ErrorAction SilentlyContinue
Write-Host '--- dry run: Start-AzureEnv.ps1 -Name dev1 -Location westeurope -Profile scale-to-zero ---'
Write-Host $drySz
Write-Host '--- end of dry run ---'
Assert-True ($drySz -notmatch 'must not be called' -and $drySzImg -notmatch 'must not be called') 'the dry runs of the profile call no az command'
Assert-True ($drySz -match 'profile: scale-to-zero' -and $drySz -match 'databases\s+: app\s+\(serverless' -and $drySz -notmatch 'db1' -and $drySz -match 'IDLE PER MONTH' -and $drySz -match 'provider show --namespace Microsoft\.Storage') 'dry run: the profile, only the database app, the idle figure and the Storage provider check'
Assert-True (([regex]::Matches($drySz, 'serverless database \(GP_S_Gen5_1, auto-pause after 15 minutes, minimum 0\.5 vCore\): app')).Count -eq 1 -and ([regex]::Matches($drySz, 'scale to zero \(CLD-084\): Storage account stmt[0-9a-f]{16}')).Count -eq 2) 'dry run: one serverless database deployment and the queue in both hosting deployments (migrate job first, then the app)'
Assert-True ($drySz -match 'container registry crmt[0-9a-f]{16}' -and $drySzImg -notmatch 'container registry crmt' -and $drySzImg -match 'external image' -and $drySzImg -match 'scale to zero \(CLD-084\)') 'dry run: without -Image the per-run registry is built as for hosting; with -Image none'
Assert-True ($drySz -notmatch '(?i)runtime board|service bus namespace|monitoring \(CLD-077\)') 'dry run: no board, broker or monitoring'
$szStart = Read-Text 'eng/azure/Start-AzureEnv.ps1'
Assert-True ($szStart -match "ValidateSet\('database', 'hosting', 'scale-to-zero'\)" -and $szStart -match '-Serverless:\$scaleToZero' -and ([regex]::Matches($szStart, '-ScaleToZero:\$scaleToZero')).Count -eq 2) 'Start: the profile is in the validated set; the serverless database and the profile reach every hosting deployment'
Assert-True ((Read-Text 'eng/azure/Invoke-AzureUp.ps1') -match 'scaleToZero\s+= @\{ value = \[bool\]\$ScaleToZero \}' -and (Read-Text 'eng/azure/Invoke-AzureUp.ps1') -match 'busyStorageName\s+= @\{ value = \$\(if \(\$ScaleToZero\) \{ \$names\.StorageAccount \}' -and (Read-Text '.github/workflows/azure.yml') -notmatch '(?i)ScaleToZero|scale-to-zero') 'Invoke-AzureUp passes the profile; the CI workflows never use it'

Write-Host '== no secrets or personal data in the files of this module (CLD-023)'
$files = @()
$files += Get-ChildItem (Join-Path $repo 'deploy/azure') -Recurse -File
$files += Get-ChildItem (Join-Path $repo '.github') -Recurse -File
$files += Get-ChildItem (Join-Path $repo 'eng/azure') -Recurse -File
$files += Get-ChildItem (Join-Path $repo 'eng/release') -Recurse -File -ErrorAction SilentlyContinue
$files += Get-Item (Join-Path $repo 'eng/test-azure-fast.ps1'), (Join-Path $repo 'docs/specs/cloud.md')
$patterns = [ordered]@{
    'GUID'            = '(?i)\b(?!0{8}-0{4}-0{4}-0{4}-0{12})[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b'
    'email address'   = '(?i)\b[a-z0-9._%+-]+@(?!example\.)[a-z0-9.-]+\.[a-z]{2,}\b'
    'machine path'    = '(?i)\b[A-Z]:\\(Users|PROJECTS|home)\b|/home/[a-z]|/Users/[a-z]'
    'token'           = '(?i)ghp_[A-Za-z0-9]{20,}|github_pat_|AccountKey=|-----BEGIN [A-Z ]*PRIVATE KEY|client[_-]?secret\s*[:=]\s*\S{8,}'
    'literal password'= '(?i)Password=(?!\$|<)[^;\s]{3,}'
}
$hits = 0
# Public, well-known built-in role definition IDs (not tenant values): the only GUIDs allowed in these files.
$publicBuiltInRoleIds = @('e147488a-f6f5-4113-8e2d-b22465e65bf6',   # Key Vault Crypto Service Encryption User
    '7f951dda-4ed3-4680-a7ca-43fe172d538d',                          # AcrPull (CLD-056)
    '69a216fc-b8fb-44d8-bc22-1f3c2cd27a39',                          # Azure Service Bus Data Sender (CLD-068)
    '4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0',                          # Azure Service Bus Data Receiver (CLD-068)
    '974c5e8b-45b9-4653-ba55-5b416a2d0dcb')                          # Storage Queue Data Contributor (CLD-089)
foreach ($f in $files) {
    $t = [IO.File]::ReadAllText($f.FullName)
    foreach ($id in $publicBuiltInRoleIds) { $t = $t.Replace($id, '<built-in-role-id>') }
    foreach ($k in $patterns.Keys) {
        if ($t -match $patterns[$k]) {
            if ($f.Name -eq 'Test-AzureScripts.ps1') { continue }   # this file holds the patterns
            $hits++; Write-Host "  FAIL $($f.Name): $k"
        }
    }
}
Assert-True ($hits -eq 0) "scanned $($files.Count) files, no secret or personal value"

if (-not $SkipBicep -and (Get-Command az -ErrorAction SilentlyContinue)) {
    Write-Host '== bicep build and lint (offline)'
    function Write-BicepFailure([string]$what, $exit, [string]$out, [string]$err) {
        # Show why a check failed so the CI log names the cause: stderr, the last 15 lines of stdout, and every diagnostic line (each cut to 300 characters).
        $cut = { param($t) @(($t -split "`r?`n") | Where-Object { $_.Trim() } | ForEach-Object { $_.Trim().Substring(0, [Math]::Min(300, $_.Trim().Length)) }) }
        $o = & $cut $out; $e = & $cut $err
        Write-Host "  bicep $what failed (exit code $exit); stdout lines: $($o.Count), stderr lines: $($e.Count)"
        foreach ($line in ($e | Select-Object -First 30)) { Write-Host "    stderr| $line" }
        foreach ($line in ($o | Select-Object -Last 15)) { Write-Host "    last  | $line" }
        foreach ($line in (($o + $e) | Where-Object { $_ -match 'Warning|Error|BCP|WARNING|ERROR' } | Select-Object -First 30)) { Write-Host "    diag  | $line" }
    }
    $ErrorActionPreference = 'Continue'   # az prints a "new Bicep release" warning on stderr, which Windows PowerShell 5.1 would turn into an error
    Remove-Item 'function:global:az' -ErrorAction SilentlyContinue   # the dry-run checks above define a mock of az; the real one is called below
    Remove-Item 'function:az' -ErrorAction SilentlyContinue
    $azExe = (Get-Command az -CommandType Application | Select-Object -First 1).Source
    $azVer = (& $azExe bicep version --only-show-errors 2>&1 | Out-String); Write-Host "  az: $($azVer.Trim())"
    foreach ($b in 'main.bicep', 'modules/sql-server.bicep', 'modules/sql-databases.bicep', 'modules/container-apps.bicep', 'modules/key-vault.bicep', 'modules/container-registry.bicep', 'modules/registry-pull.bicep', 'modules/service-bus.bicep', 'modules/storage-queue.bicep', 'modules/log-workspace.bicep', 'modules/monitoring.bicep', 'foundation/budget.bicep') {
        $p = Join-Path $repo "deploy/azure/$b"
        # stdout and stderr are captured separately (stderr to a temp file), so a stderr notice cannot hide in the generated JSON
        $errFile = [System.IO.Path]::GetTempFileName()
        $o = & $azExe bicep build --file $p --stdout 2> $errFile
        $buildExit = $global:LASTEXITCODE   # never assign $LASTEXITCODE at script scope: it would shadow the global one
        $o = $o | Out-String
        $e =(Get-Content -Raw -Path $errFile -ErrorAction SilentlyContinue) + ''
        $buildOk = ($buildExit -eq 0 -and $e -notmatch ': (Warning|Error) ')
        Assert-True $buildOk "bicep build $b"
        if (-not $buildOk) { Write-BicepFailure "build $b" $buildExit $o $e }
        $l = & $azExe bicep lint --file $p 2> $errFile
        $lintExit = $global:LASTEXITCODE
        $l = $l | Out-String
        $e =(Get-Content -Raw -Path $errFile -ErrorAction SilentlyContinue) + ''
        Remove-Item $errFile -ErrorAction SilentlyContinue
        $lintOk = ($lintExit -eq 0 -and $e -notmatch ': (Warning|Error) ' -and $l -notmatch ': (Warning|Error) ')
        Assert-True $lintOk "bicep lint $b"
        if (-not $lintOk) { Write-BicepFailure "lint $b" $lintExit $l $e }
    }
}

Write-Host ''
Write-Host "Passed: $script:pass, failed: $script:fail"
if ($script:fail -gt 0) { exit 1 }
exit 0
