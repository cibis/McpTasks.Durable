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
Assert-True ($st2.AzureUsd -gt 1.00 -and $st2.AzureUsd -lt 1.20) 'stage 2 at 90 minutes is reported above 1.00 USD (CLD-017: the guard needs a deliberate budget)'
$st2s1 = Get-RunCostEstimate -Usage (New-StandardUsage -Tier 'full' -Groups 4 -GroupSku 'S2' -Stage2 $true -SystemSku 'S1') -Prices $prices
Assert-True ($st2s1.AzureUsd -gt 1.00 -and $st2s1.AzureUsd -lt 1.10) "stage 2 with an S1 system database is reported above 1.00 USD ($($st2s1.AzureUsd))"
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
Assert-True ($LASTEXITCODE -eq 1) 'the script exits 1 for stage 2 at the default 1.00 budget (estimate 1.18)'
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
Assert-True ($splatOut -notmatch 'Cannot validate argument' -and $splatOut -match '1\.1') 'the hashtable shape binds Tier, Groups and Stage2 in Get-RunCostEstimate.ps1'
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
Assert-True ((Get-RefusedAddress "Client with IP address '13.86.110.152' is not allowed to access the server.") -eq '13.86.110.152') 'refusal text: the address is parsed'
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
Assert-True ($settext.Contains('0.0403') -and $settext.Contains('0.2886')) 'SETUP.md quotes the current hourly cost estimates of a developer environment'
Assert-True ($settext.Contains('0.2956') -and $settext.Contains('2.5084') -and $settext.Contains('0.167') -and $settext -match 'az acr build' -and $settext -match 'InvalidDeploymentLocation' -and $settext -match 'az deployment sub delete --name mcptasks-dev-' -and $settext -match 'TasksOperationsNotAllowed' -and $settext -match 'Checklist of the build route') 'SETUP.md quotes the registry numbers, the build route, its two known errors and the checklist of the build route (CLD-056 to CLD-058)'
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
    '7f951dda-4ed3-4680-a7ca-43fe172d538d')                          # AcrPull (CLD-056)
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
    foreach ($b in 'main.bicep', 'modules/sql-server.bicep', 'modules/sql-databases.bicep', 'modules/container-apps.bicep', 'modules/key-vault.bicep', 'modules/container-registry.bicep', 'modules/registry-pull.bicep', 'foundation/budget.bicep') {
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
