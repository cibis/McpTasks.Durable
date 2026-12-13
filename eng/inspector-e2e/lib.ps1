# Shared helpers for the Inspector end-to-end environment. Dot-source this file.
# Windows PowerShell 5.1 compatible. Runtime output (.state, reports, node_modules) is gitignored.

$script:Root       = $PSScriptRoot
$script:RepoRoot   = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$script:ComposeDir = Join-Path $script:RepoRoot 'deploy\compose'
$script:StateDir   = Join-Path $script:Root '.state'
$script:StateFile  = Join-Path $script:StateDir 'state.json'
$script:Project    = 'mcptasks-insp'
. (Join-Path $PSScriptRoot 'azure-lib.ps1')   # the Azure target (-Target azure): read-only helpers

# Optional OAuth mode (-WithAuth). Two extra Inspector sessions (alice, bob) use the port blocks after the six normal ones:
# block n is CLIENT_PORT 6300+10n, +1 sandbox, +2 app origin. All Inspector ports lie in 6310 to 6382, in blocks of three that start at a multiple of ten (6379, Redis, is not one of them).
$script:KeycloakPort    = 18180
$script:AuthSamplePort  = 18200
$script:InspectorPortMin = 6310
$script:InspectorPortMax = 6382
$script:AuthUsers = @(
    @{ name = 'alice'; password = 'Alice-Throwaway-1'; block = 7 },   # realm test users, see deploy/compose/README.md
    @{ name = 'bob';   password = 'Bob-Throwaway-1';   block = 8 }
)
$script:KeycloakAdmin = 'kc-admin-throwaway'
$script:KeycloakAdminPassword = 'Kc-Admin-Throwaway-1'   # deploy/compose/README.md, throwaway

function Write-Step([string]$Message) { Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $Message) -ForegroundColor Cyan }

function Write-Utf8NoBom([string]$Path, [string]$Text) {
    [IO.File]::WriteAllText($Path, $Text, (New-Object Text.UTF8Encoding($false)))
}

function Save-State($State) {
    New-Item -ItemType Directory -Force $script:StateDir | Out-Null
    Write-Utf8NoBom $script:StateFile ($State | ConvertTo-Json -Depth 8)
}

function Read-State {
    if (-not (Test-Path $script:StateFile)) { return $null }
    return Get-Content $script:StateFile -Raw | ConvertFrom-Json
}

function Get-PrerequisiteProblems([int]$Sessions = 2, [switch]$NeedBrowser, [switch]$WithBoard, [switch]$WithAuth, [switch]$Azure) {
    <# Returns a list of readable problems (empty when everything needed is in place). #>
    $problems = @()
    if ($Azure) { }   # the Azure target needs no Docker: the server runs in Azure (its own checks: Get-AzurePrerequisiteProblems)
    elseif (-not (Get-Command docker -ErrorAction SilentlyContinue)) { $problems += 'Docker is not installed (docker not found on the PATH).' }
    else {
        & docker info --format '{{.ServerVersion}}' 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { $problems += 'Docker is installed but not running. Start Docker Desktop and try again.' }
        else {
            & docker compose version 2>$null | Out-Null
            if ($LASTEXITCODE -ne 0) { $problems += 'Docker Compose v2 is missing ("docker compose version" fails).' }
        }
    }
    if (-not (Get-Command node -ErrorAction SilentlyContinue)) { $problems += 'Node.js is not installed (node not found on the PATH). Install it from https://nodejs.org.' }
    elseif (-not (Get-Command npm -ErrorAction SilentlyContinue)) { $problems += 'npm is not on the PATH (it comes with Node.js).' }
    if ($NeedBrowser -and $env:INSPECTOR_E2E_BROWSER -ne 'chromium') {
        $chrome = @("$env:ProgramFiles\Google\Chrome\Application\chrome.exe", "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe", "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe") |
            Where-Object { $_ -and (Test-Path $_) }
        if (-not $chrome) { $problems += 'Google Chrome was not found. Install it, or use Playwright''s Chromium (see README.md, section Browser).' }
    }
    if ($WithAuth) {
        $sdks = @(& dotnet --list-sdks 2>$null | Where-Object { $_ -match '^10\.' })
        if (-not (Get-Command dotnet -ErrorAction SilentlyContinue) -or $sdks.Count -eq 0) {
            $problems += '-WithAuth needs the .NET 10 SDK on the PATH to build the authenticated sample (dotnet --list-sdks shows no 10.x). Install it from https://dotnet.microsoft.com/download/dotnet/10.0. The other tests of this folder need no .NET at all.'
        }
    }
    $need = $(if (-not $Azure) { @(18081, 18082, 15432, 18474) }) + $(if ($WithBoard) { 18090 }) + (1..$Sessions | ForEach-Object { 6300 + 10 * $_; 6301 + 10 * $_; 6302 + 10 * $_ })
    if ($WithAuth) {
        $need += @($script:KeycloakPort, $script:AuthSamplePort)
        $need += $script:AuthUsers | ForEach-Object { 6300 + 10 * $_.block; 6301 + 10 * $_.block; 6302 + 10 * $_.block }
    }
    $busy = $need | Where-Object { -not (Test-PortFree $_) }
    if ($busy) { $problems += "These ports are in use: $($busy -join ', '). Run Stop-InspectorEnv.ps1, or stop the program that uses them." }
    return $problems
}

function Install-Dependencies {
    <# Installs the Inspector, a private Node 22 and Playwright into this folder, plus Playwright's video recorder.
       Needs only Node.js with npm on the PATH (to run npm). Skipped when already done. #>
    $marker = Join-Path $script:Root 'node_modules\.setup-complete'
    if (Test-Path $marker) { return }
    if (-not (Get-Command npm -ErrorAction SilentlyContinue)) { throw 'Node.js with npm is required to install the test tools (see README.md).' }
    Push-Location $script:Root
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'   # npm prints engine warnings on stderr; judge by exit code and results instead
    try {
        Write-Step 'Installing the Inspector, Node 22 and Playwright (first run only, about a minute)'
        & npm install --no-audit --no-fund 2>&1 | Out-Null
        # npm skips the native rolldown binding when the system Node is older than the Inspector asks for: add it by hand.
        $binding = Join-Path $script:Root 'node_modules\@rolldown\binding-win32-x64-msvc'
        if (-not (Test-Path $binding)) {
            $ver = (Get-Content (Join-Path $script:Root 'node_modules\rolldown\package.json') -Raw | ConvertFrom-Json).version
            Write-Step "Adding the native rolldown binding $ver"
            & npm install --no-audit --no-fund --no-save "@rolldown/binding-win32-x64-msvc@$ver" 2>&1 | Out-Null
        }
        if (-not (Test-Path (Join-Path $script:Root 'node_modules\@modelcontextprotocol\inspector'))) { throw 'npm install did not install the Inspector.' }
        Write-Step 'Downloading the Playwright video recorder (ffmpeg, about 2 MB)'
        & node (Join-Path $script:Root 'node_modules\playwright\cli.js') install ffmpeg 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not download the Playwright video recorder.' }
        New-Item -ItemType File -Force $marker | Out-Null
    } finally { $ErrorActionPreference = $previous; Pop-Location }
}

function Test-PortFree([int]$Port) {
    $busy = Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue
    return -not $busy
}

function Stop-ProcessTree([int]$ProcessId) {
    if ($ProcessId -le 0) { return }
    & taskkill.exe /PID $ProcessId /T /F 2>&1 | Out-Null
}

$script:BoardOn = $false
$script:AuthOn = $false
function Get-ProfileArguments([string[]]$Arguments) {
    # The board's and the auth profile are on when requested, and always for 'down' so that their containers are removed too.
    # compose.e2e.yaml: the e2e override (app1 has 3 running slots, see the file).
    $p = @('-f', 'compose.yaml', '-f', (Join-Path $script:Root 'compose.e2e.yaml'), '--profile', 'postgres')
    if ($script:BoardOn -or $Arguments -contains 'down') { $p += @('--profile', 'board-postgres') }
    if ($script:AuthOn -or $Arguments -contains 'down') { $p += @('--profile', 'auth') }
    return $p
}

function Invoke-Compose([string[]]$Arguments) {
    # Output goes to the console; the function returns only the exit code.
    # Docker writes progress to stderr: do not let a strict error preference turn that into a failure.
    Push-Location $script:ComposeDir
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $env:MCPTASKS_PROJECT = $script:Project
        & docker compose @(Get-ProfileArguments $Arguments) -p $script:Project @Arguments 2>&1 | ForEach-Object { "$_" } | Out-Host
        return $LASTEXITCODE
    } finally { $ErrorActionPreference = $previous; Pop-Location }
}

function Get-ComposeOutput([string[]]$Arguments) {
    Push-Location $script:ComposeDir
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $env:MCPTASKS_PROJECT = $script:Project
        return (& docker compose @(Get-ProfileArguments $Arguments) -p $script:Project @Arguments 2>$null)
    } finally { $ErrorActionPreference = $previous; Pop-Location }
}

function Wait-Http([string]$Url, [int]$TimeoutSeconds = 60) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $r = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 5
            if ($r.StatusCode -eq 200) { return $true }
        } catch { }
        Start-Sleep -Milliseconds 700
    }
    return $false
}

function New-Token { -join ((1..40) | ForEach-Object { '{0:x}' -f (Get-Random -Maximum 16) }) }

function Stop-Environment([string]$Target = '') {
    <# Removes everything the start script created (also the OAuth parts: Keycloak, the authenticated sample, its Inspectors and their token stores). Safe to run twice and after a partial start.
       Azure target: removes only the local Inspector processes and state; it NEVER calls az and changes nothing in Azure. #>
    $state = Read-State
    $azure = ($Target -eq 'azure') -or ($state -and $state.target -eq 'azure')
    Write-Step 'Tearing down the test environment'
    if ($state) {
        foreach ($proc in @($state.helperPids) + @($state.sessions | ForEach-Object { $_.pid })) {
            if ($proc) { Stop-ProcessTree ([int]$proc) }
        }
    }
    if ($state -and $state.auth) {
        foreach ($proc in @($state.auth.samplePid) + @($state.auth.sessions | ForEach-Object { $_.pid })) {
            if ($proc) { Stop-ProcessTree ([int]$proc) }
        }
    }
    # The authenticated sample of this repository, found by its file name (also when it was not recorded).
    Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*mcp-server-authenticated*' -and $_.CommandLine -like "*$($script:RepoRoot)*" } |
        ForEach-Object { Stop-ProcessTree ([int]$_.ProcessId) }
    # Any leftover Inspector process started from this folder.
    Get-CimInstance Win32_Process -Filter "Name='node.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like "*$($script:Root)*" } |
        ForEach-Object { Stop-ProcessTree ([int]$_.ProcessId) }
    if (-not $azure) {
        $code = Invoke-Compose @('down', '--volumes', '--remove-orphans')
        if ($code -ne 0) { Write-Warning "docker compose down exited with $code" }
    }
    # Token stores, API tokens and configs of the OAuth sessions (.state/auth-*): remove them even when a process held them a moment ago.
    for ($try = 1; $try -le 3; $try++) {
        Get-ChildItem $script:StateDir -Filter 'auth-*' -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        if (-not (Get-ChildItem $script:StateDir -Filter 'auth-*' -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Seconds 1
    }
    foreach ($f in 'state.json') { Remove-Item (Join-Path $script:StateDir $f) -ErrorAction SilentlyContinue }
    Get-ChildItem $script:StateDir -Filter 'session-*.json' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    # Verify: no container, volume, network or listening port of the environment remains.
    $left = @()
    if (-not $azure) {
        $names = docker ps -a --filter "label=com.docker.compose.project=$($script:Project)" --format '{{.Names}}' 2>$null
        if ($names) { $left += "containers: $($names -join ', ')" }
        $vols = docker volume ls --filter "label=com.docker.compose.project=$($script:Project)" --format '{{.Name}}' 2>$null
        if ($vols) { $left += "volumes: $($vols -join ', ')" }
        $nets = docker network ls --filter "label=com.docker.compose.project=$($script:Project)" --format '{{.Name}}' 2>$null
        if ($nets) { $left += "networks: $($nets -join ', ')" }
    }
    $fixedPorts = $(if ($azure) { @() } else { @(18081, 18082, 15432, 18474, 18090, $script:KeycloakPort, $script:AuthSamplePort) })
    $ports = Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
        Where-Object { $_.LocalPort -in $fixedPorts -or ($_.LocalPort -ge $script:InspectorPortMin -and $_.LocalPort -le $script:InspectorPortMax -and ($_.LocalPort % 10) -le 2) }
    if ($ports) { $left += "listening ports: $(($ports | ForEach-Object LocalPort | Sort-Object -Unique) -join ', ')" }
    if (Get-ChildItem $script:StateDir -Filter 'auth-*' -ErrorAction SilentlyContinue) { $left += 'token stores or configs in .state/auth-*' }
    $procs = @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*mcp-server-authenticated*' -and $_.CommandLine -like "*$($script:RepoRoot)*" })
    if ($procs.Count -gt 0) { $left += "authenticated sample process(es): $(($procs | ForEach-Object ProcessId) -join ', ')" }
    if ($left.Count -eq 0) { Write-Step $(if ($azure) { 'Teardown verified: no local Inspector process or port is left.' } else { 'Teardown verified: nothing of the environment is left.' }) }
    else { Write-Warning ("Left behind: " + ($left -join '; ')) }
    if ($azure) { Write-AzureStopNotice $state.azure }
    return ($left.Count -eq 0)
}

function Start-AuthEnvironment {
    <# -WithAuth: Keycloak (profile auth of the same project), the authenticated sample on 127.0.0.1:18200 and one
       Inspector per user (alice, bob), not connected. Records everything in $State.auth so that teardown finds it. #>
    param([Parameter(Mandatory)]$State, [ValidateSet('static', 'dynamic')][string]$AuthClient = 'static')
    $kc = "http://127.0.0.1:$($script:KeycloakPort)"
    $sample = "http://127.0.0.1:$($script:AuthSamplePort)"
    $State.auth = [ordered]@{ client = $AuthClient; keycloak = $kc; sample = "$sample/mcp"; samplePid = 0; sessions = @() }
    Save-State $State

    Write-Step 'Starting Keycloak (profile auth, same Compose project); the first start pulls the image and needs about 30 s'
    $script:AuthOn = $true
    if ((Invoke-Compose @('up', '--wait', 'keycloak')) -ne 0) { throw 'docker compose up keycloak failed' }
    if (-not (Wait-Http "$kc/realms/mcptasks/.well-known/openid-configuration" 120)) { throw 'Keycloak realm mcptasks did not answer (discovery document)' }

    Write-Step 'Building the authenticated sample (Release, quiet)'
    Push-Location (Join-Path $script:RepoRoot 'samples\McpTasks.Sample.Authenticated')
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $buildOut = & dotnet build -c Release -nologo -v q 2>&1 | ForEach-Object { "$_" }; $buildCode = $LASTEXITCODE }
    finally { $ErrorActionPreference = $previous; Pop-Location }
    $dll = Join-Path $script:RepoRoot 'artifacts\bin\McpTasks.Sample.Authenticated\release\mcp-server-authenticated.dll'
    if ($buildCode -ne 0 -or -not (Test-Path $dll)) { throw ("dotnet build of the authenticated sample failed (exit $buildCode):`n" + (($buildOut | Select-Object -Last 25) -join "`n")) }

    Write-Step 'Migrating the database for the authenticated sample (owner login)'
    $env:ConnectionStrings__Tasks = 'Host=127.0.0.1;Port=15432;Database=mcptasks;Username=mcptasks_owner;Password=owner-dev-password'
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $migOut = & dotnet $dll migrate 2>&1 | ForEach-Object { "$_" }; $migCode = $LASTEXITCODE }
    finally { $ErrorActionPreference = $previous; Remove-Item Env:ConnectionStrings__Tasks -ErrorAction SilentlyContinue }
    if ($migCode -ne 0) { throw ("the sample's migrate failed (exit $migCode):`n" + (($migOut | Select-Object -Last 25) -join "`n")) }

    Write-Step "Starting the authenticated sample on $sample"
    $env:ConnectionStrings__Tasks = 'Host=127.0.0.1;Port=15432;Database=mcptasks;Username=mcptasks_app;Password=app-dev-password'
    $env:Authentication__Authority = "$kc/realms/mcptasks"
    $env:Authentication__Audience = "$sample/mcp"
    $env:Authentication__ResourceUrl = "$sample/mcp"
    $env:Authentication__RequireHttpsMetadata = 'false'
    $env:ASPNETCORE_URLS = $sample
    try {
        $log = Join-Path $script:StateDir 'auth-sample.log'
        $p = Start-Process dotnet -ArgumentList "`"$dll`"" -WindowStyle Hidden -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
        $State.auth.samplePid = $p.Id
        Save-State $State
    } finally {
        Remove-Item Env:ConnectionStrings__Tasks, Env:Authentication__Authority, Env:Authentication__Audience, Env:Authentication__ResourceUrl, Env:Authentication__RequireHttpsMetadata, Env:ASPNETCORE_URLS -ErrorAction SilentlyContinue
    }
    if (-not (Wait-Http "$sample/.well-known/oauth-protected-resource" 60)) { throw 'the authenticated sample did not start (see .state\auth-sample.log.err)' }

    $node22 = Join-Path $script:Root 'node_modules\.bin\node.cmd'
    $launcher = Join-Path $script:Root 'node_modules\@modelcontextprotocol\inspector\clients\launcher\build\index.js'
    foreach ($u in $script:AuthUsers) {
        $name = $u.name
        $entry = [ordered]@{ type = 'http'; url = "$sample/mcp"; protocolEra = 'modern' }
        if ($AuthClient -eq 'static') { $entry.oauth = [ordered]@{ clientId = 'mcp-test-client' } }
        $config = Join-Path $script:StateDir "auth-$name.json"
        Write-Utf8NoBom $config ([ordered]@{ mcpServers = [ordered]@{ authsample = $entry } } | ConvertTo-Json -Depth 6)
        $storage = Join-Path $script:StateDir "auth-$name"
        New-Item -ItemType Directory -Force $storage | Out-Null
        $storageFwd = $storage.Replace('\', '/')
        $clientPort = 6300 + 10 * $u.block
        $token = New-Token
        $env:CLIENT_PORT = "$clientPort"; $env:MCP_SANDBOX_PORT = "$($clientPort + 1)"; $env:MCP_APP_ORIGIN_PORT = "$($clientPort + 2)"
        $env:MCP_AUTO_OPEN_ENABLED = 'false'; $env:MCP_INSPECTOR_API_TOKEN = $token
        $env:MCP_STORAGE_DIR = $storageFwd; $env:MCP_INSPECTOR_SECRET_STORE = 'file'; $env:MCP_INSPECTOR_SECRET_FILE = "$storageFwd/secrets.json"
        try {
            $ilog = Join-Path $script:StateDir "auth-inspector-$name.log"
            $ip = Start-Process $node22 -ArgumentList "`"$launcher`"", '--web', '--config', "`"$config`"" -WindowStyle Hidden -PassThru `
                -RedirectStandardOutput $ilog -RedirectStandardError "$ilog.err"
        } finally {
            Remove-Item Env:CLIENT_PORT, Env:MCP_SANDBOX_PORT, Env:MCP_APP_ORIGIN_PORT, Env:MCP_AUTO_OPEN_ENABLED, Env:MCP_INSPECTOR_API_TOKEN, Env:MCP_STORAGE_DIR, Env:MCP_INSPECTOR_SECRET_STORE, Env:MCP_INSPECTOR_SECRET_FILE -ErrorAction SilentlyContinue
        }
        $State.auth.sessions += [ordered]@{ user = $name; pid = $ip.Id; clientPort = $clientPort; token = $token; storage = $storage
            url = "http://127.0.0.1:${clientPort}?MCP_INSPECTOR_API_TOKEN=$token" }
        Save-State $State
        Write-Step "Inspector for $name starting on port $clientPort"
    }
    foreach ($s in $State.auth.sessions) {
        if (-not (Wait-Http "http://127.0.0.1:$($s.clientPort)" 60)) { throw "Inspector for $($s.user) did not start (see .state\auth-inspector-$($s.user).log.err)" }
    }
}

function Write-AuthBlock($Auth) {
    <# Prints the OAuth part of the environment (no OAuth tokens are ever stored or printed). #>
    Write-Host ''
    Write-Host "OAuth login mode (client: $($Auth.client))" -ForegroundColor Green
    Write-Host "  authenticated sample   $($Auth.sample)"
    Write-Host "  Keycloak               $($Auth.keycloak)/realms/mcptasks"
    Write-Host "  Keycloak admin console $($Auth.keycloak)/admin/   user $($script:KeycloakAdmin) / $($script:KeycloakAdminPassword) (realm master, throwaway)"
    foreach ($s in $Auth.sessions) {
        $pw = ($script:AuthUsers | Where-Object { $_.name -eq $s.user }).password
        Write-Host ("  Inspector for {0,-6} {1}" -f $s.user, $s.url)
        Write-Host ("    sign in as {0} / {1}  (throwaway test user of the realm)" -f $s.user, $pw)
    }
    Write-Host '  In each window switch on the server "authsample"; the browser goes to Keycloak. Tests: MANUAL-TESTS.md, section "Sign in with a real OAuth login".' -ForegroundColor Yellow
}
