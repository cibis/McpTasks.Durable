<# Tests of the PowerShell side of -Target azure with a fake az and a fake docker (no Azure, no Docker). Run: powershell -File eng\inspector-e2e\tests\Test-AzureMode.ps1
   Covers: replica parsing, the secrets file reader, the read-only guard, the refused parameter combinations, the prerequisite
   messages (including the task database, and that its password is never printed), and that Stop-Environment in Azure mode calls neither az nor docker. #>
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'lib.ps1')
$script:failures = 0
function Assert-True($ok, [string]$name) { if ($ok) { Write-Host "PASS  $name" } else { Write-Host "FAIL  $name" -ForegroundColor Red; $script:failures++ } }

# --- fakes ---------------------------------------------------------------------------------------------------------------------
$script:azCalls = @(); $script:dockerCalls = @(); $script:azLoggedIn = $true; $script:azExtensions = "account`ncontainerapp"
function az {
    $script:azCalls += ,(@($args) -join ' ')
    $global:LASTEXITCODE = 0
    $a = @($args) -join ' '
    if ($a -like 'account show*') { if ($script:azLoggedIn) { 'DEV' } else { $global:LASTEXITCODE = 1; 'ERROR: Please run az login' } }
    elseif ($a -like 'extension list*') { $script:azExtensions }
    elseif ($a -like 'containerapp replica list*') { 'WARNING: altered by extension'; 'ca-sample--x-aaa'; 'ca-sample--x-bbb' }
    elseif ($a -like 'containerapp show*') { 'ca-sample' }
    else { $global:LASTEXITCODE = 2; 'unexpected' }
}
function docker { $script:dockerCalls += ,(@($args) -join ' '); $global:LASTEXITCODE = 0 }
function Get-AzureHealthStatus([string]$BaseUrl) { return $script:health }
$script:health = 200

# --- secrets file ---------------------------------------------------------------------------------------------------------------
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("inspector-azure-test-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $tmp | Out-Null
try {
    $secret = 'Sup3r-Secret-Pa55word'
    @{ environment = 'dev1'; resourceGroup = 'rg-mcptasks-dev-dev1'; profile = 'hosting'; adminPassword = $secret; baseUrl = 'https://ca-sample.example.azurecontainerapps.io/'
       databases = @(@{ name = 'db1'; connectionString = "Server=x;Password=$secret" })
       appDatabase = @{ name = 'app'; connectionString = "Server=tcp:127.0.0.1,1;Database=app;User ID=u;Password=$secret;Connect Timeout=2" } } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $tmp 'azure-env-dev1.json') -Encoding UTF8
    @{ resourceGroup = 'rg-x'; profile = 'database' } | ConvertTo-Json | Set-Content (Join-Path $tmp 'azure-env-dbonly.json') -Encoding UTF8
    $e = Read-AzureEnvFile 'dev1' $tmp
    Assert-True ($e.ResourceGroup -eq 'rg-mcptasks-dev-dev1' -and $e.BaseUrl -eq 'https://ca-sample.example.azurecontainerapps.io') 'secrets file: resource group and base URL (no trailing slash)'
    Assert-True ((($e | ConvertTo-Json) -notmatch [regex]::Escape($secret)) -and (-not $e.Contains('adminPassword'))) 'secrets file: the reader returns no password or connection string'
    foreach ($bad in 'missing', 'Dev1', '../x', '') { $threw = $false; try { Read-AzureEnvFile $bad $tmp | Out-Null } catch { $threw = $true }; Assert-True $threw "secrets file: '$bad' is refused" }
    $msg = ''; try { Read-AzureEnvFile 'dbonly' $tmp | Out-Null } catch { $msg = $_.Exception.Message }
    Assert-True ($msg -match 'no sample server') 'secrets file: a database-only environment is refused with a clear message'
    $msg = ''; try { Read-AzureEnvFile 'nonexist' $tmp | Out-Null } catch { $msg = $_.Exception.Message }
    Assert-True ($msg -match 'Start-AzureEnv.ps1' -and $msg -notmatch [regex]::Escape($secret)) 'secrets file: a missing file says how to create the environment'

    # --- parsing ---------------------------------------------------------------------------------------------------------------
    $r = Get-AzureReplicas $e
    Assert-True ($r.Count -eq 2 -and $r[0] -eq 'ca-sample--x-aaa') 'replica discovery: two replicas, the warning line is dropped'
    Assert-True ((ConvertFrom-AzureReplicaOutput '').Count -eq 0) 'replica parsing: empty output is no replica'

    # --- read-only guard ---------------------------------------------------------------------------------------------------------
    $script:azCalls = @()
    foreach ($cmd in @(@('containerapp', 'update', '-g', 'x', '-n', 'y', '--min-replicas', '1'), @('containerapp', 'revision', 'restart', '-g', 'x'), @('group', 'delete', '-n', 'x'), @('containerapp', 'delete'))) {
        $threw = $false; try { Invoke-Az $cmd | Out-Null } catch { $threw = $true }
        Assert-True $threw "read-only guard refuses: az $($cmd[0..2] -join ' ')"
    }
    Assert-True ($script:azCalls.Count -eq 0) 'read-only guard: a refused command is never run'
    foreach ($cmd in @(@('containerapp', 'show'), @('containerapp', 'replica', 'list'))) { Assert-True (Test-AzureReadOnly $cmd) "read-only guard allows: az $($cmd -join ' ')" }

    # --- refused parameter combinations ----------------------------------------------------------------------------------------------
    Assert-True ((Test-StartParameters -Target azure -AzureEnv '') -match 'needs -AzureEnv') 'refused: -Target azure without -AzureEnv'
    Assert-True ((Test-StartParameters -Target azure -AzureEnv dev1 -WithBoard) -match 'WithBoard') 'refused: -WithBoard with azure'
    Assert-True ((Test-StartParameters -Target azure -AzureEnv dev1 -WithAuth) -match 'WithAuth') 'refused: -WithAuth with azure'
    Assert-True ((Test-StartParameters -Target azure -AzureEnv dev1 -InstancesGiven) -match 'Instances') 'refused: -Instances with azure'
    Assert-True ((Test-StartParameters -Target local -AzureEnv dev1) -match 'only goes with') 'refused: -AzureEnv with local'
    Assert-True ((Test-StartParameters -Target local -DryRun) -match 'DryRun') 'refused: -DryRun with local'
    Assert-True ($null -eq (Test-StartParameters -Target azure -AzureEnv dev1 -DryRun)) 'allowed: azure with -AzureEnv (and -DryRun)'
    Assert-True ($null -eq (Test-StartParameters -Target local -WithAuth -WithBoard)) 'allowed: local keeps -WithAuth and -WithBoard'

    # --- task database: the real helper against a server that is not there -------------------------------------------------------
    Assert-True ($e.SecretsFile -like '*azure-env-dev1.json') 'secrets file: its path is returned for task-db.ps1'
    $msg = Get-AzureDatabaseProblem $e
    Assert-True ($msg -match 'task database of the environment .dev1. cannot be read' -and $msg -match 'firewall') 'task database: no connection gives a message that names the firewall'
    Assert-True ($msg -notmatch [regex]::Escape($secret) -and $msg -notmatch 'User ID=') 'task database: neither password nor connection string in the message'
    $dry = Write-AzureDryRun -Env $e -Mode auto -Sessions 2 -TasksPerSession 2 6>&1 | Out-String
    Assert-True ($dry -match 'task database' -and $dry -notmatch [regex]::Escape($secret)) 'dry run: names the database checks and prints no password'
    $script:database = [pscustomobject]@{ ok = $true }
    function Invoke-AzureTaskDb($Env, [string]$Action) { return $script:database }

    # --- prerequisite messages -------------------------------------------------------------------------------------------------------
    $script:azCalls = @()
    Assert-True ((Get-AzurePrerequisiteProblems $e).Count -eq 0) 'prerequisites: everything in place gives no problem'
    Assert-True (@($script:azCalls | Where-Object { $_ -match 'update|restart|delete|scale' }).Count -eq 0) 'prerequisites: only read commands were run'
    $script:azLoggedIn = $false
    Assert-True ((Get-AzurePrerequisiteProblems $e) -match 'az login') 'prerequisites: not logged in says az login'
    $script:azLoggedIn = $true; $script:azExtensions = 'account'
    Assert-True ((Get-AzurePrerequisiteProblems $e) -match 'az extension add --name containerapp') 'prerequisites: missing extension says how to add it'
    $script:azExtensions = 'containerapp'
    $script:database = [pscustomobject]@{ ok = $false; number = 40615; error = 'Client with IP address 203.0.113.7 is not allowed to access the server.' }
    $msg = @(Get-AzurePrerequisiteProblems $e) -join ' '
    Assert-True ($msg -match 'SQL error 40615' -and $msg -match '203\.0\.113\.7' -and $msg -match 'firewall-rule create') 'prerequisites: a refused SQL address shows the address and how to allow it'
    $script:database = [pscustomobject]@{ ok = $true }; $script:health = 403
    Assert-True ((Get-AzurePrerequisiteProblems $e) -match 'ingress only lets the address given at Start') 'prerequisites: 403 explains the ingress address restriction'
    $script:health = 0
    Assert-True ((Get-AzurePrerequisiteProblems $e) -match 'nothing \(timeout') 'prerequisites: no answer is reported as timeout'
    $script:health = 200

    # --- teardown in azure mode ----------------------------------------------------------------------------------------------------
    # The teardown searches this machine for leftover processes: stop nothing for real, other runs may be going on.
    function Stop-ProcessTree([int]$ProcessId) { }
    $script:StateDir = Join-Path $tmp 'state'; $script:StateFile = Join-Path $script:StateDir 'state.json'
    Save-State ([ordered]@{ target = 'azure'; azure = [ordered]@{ env = 'dev1' }; mode = 'auto'; instances = @(); sessions = @(); helperPids = @() })
    Set-Content (Join-Path $script:StateDir 'session-1.json') '{}'
    $script:azCalls = @(); $script:dockerCalls = @()
    $out = Stop-Environment 6>&1 3>&1 | Out-String
    Assert-True ($script:azCalls.Count -eq 0) 'teardown (azure): no az command at all, so none that modifies Azure'
    Assert-True ($script:dockerCalls.Count -eq 0) 'teardown (azure): no docker command'
    Assert-True (-not (Test-Path $script:StateFile) -and -not (Test-Path (Join-Path $script:StateDir 'session-1.json'))) 'teardown (azure): local state is deleted'
    Assert-True ($out -match 'Stop-AzureEnv.ps1 -Name dev1' -and $out -match 'stays up') 'teardown (azure): says the environment stays up and how to drop it'
    # start failed before the state was saved: the Target parameter alone must keep it away from docker and az
    $script:dockerCalls = @(); $script:azCalls = @()
    Stop-Environment -Target azure 6>&1 3>&1 | Out-Null
    Assert-True ($script:azCalls.Count -eq 0 -and $script:dockerCalls.Count -eq 0) 'teardown (azure, no state recorded): no az, no docker'
} finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
if ($script:failures -gt 0) { Write-Host "$($script:failures) check(s) failed" -ForegroundColor Red; exit 1 }
Write-Host 'All checks passed.' -ForegroundColor Green
