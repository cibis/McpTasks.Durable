# Starts (or stops) the runtime board for an EXISTING hosting environment (CLD-061).
#
#   .\eng\azure\Show-AzureBoard.ps1 -Name dev1            # start, print the URL
#   .\eng\azure\Show-AzureBoard.ps1 -Name dev1 -Stop      # stop it
#   .\eng\azure\Show-AzureBoard.ps1 -Name dev1 -DryRun    # print the steps, change nothing
#
# The board (samples/McpTasks.RuntimeBoard) runs on THIS machine, listens on 127.0.0.1 only (default port 18090,
# -BoardPort), has no login of its own and reads the task database `app` of the environment with the read-only SQL user
# mcptasks_board. When the secrets file .secrets/azure-env-<name>.json has no `board` key yet, the user is created first
# with a generated password (never printed, only stored in that file). It is the same code Start-AzureEnv.ps1 -WithBoard
# runs. Refuses when the board of that environment already runs. No Azure resource is created and no az command runs;
# the SQL firewall rule for your address was created by Start (if your address changed, section 22 of SETUP.md).

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Name,
    [ValidateRange(1024, 65535)][int]$BoardPort = 18090,
    [switch]$Stop,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/AzureEnvCommon.ps1"

Assert-EnvName $Name
$secretsPath = Get-EnvSecretsPath -Name $Name

if ($Stop) {
    if ($DryRun) { Write-Host "[dry-run] a running board of $Name would be stopped (PID file .secrets/board-$Name/board.json) and its files removed"; exit 0 }
    $msg = Stop-EnvBoard -Name $Name
    if ($msg) { Write-Host "Runtime board of ${Name}: $msg." } else { Write-Host "No runtime board of $Name is running or recorded." }
    exit 0
}

if ($DryRun) {
    Write-Host '[dry-run] nothing is changed; the steps below are what a real run does.'
    Write-Host "[dry-run] refuse when the board of $Name already runs (PID file); refuse when port $BoardPort is in use; read $secretsPath (must exist, profile hosting)"
    Write-Host "[dry-run] when the file has no key 'board' the next steps create it; when it has, the login is checked and repaired if it fails"
    Write-EnvBoardDryRun -Name $Name -Port $BoardPort
    exit 0
}

try {
    $cur = Get-EnvBoardStatus -Name $Name
    if ($cur.Running) { throw "The board of '$Name' is already running: $($cur.Url) (PID $($cur.Pid)). Stop it first: .\eng\azure\Show-AzureBoard.ps1 -Name $Name -Stop" }
    [void](Read-EnvSecretsForBoard -Path $secretsPath -Name $Name)   # a missing file or another profile is reported before anything else
    $errs = @(Test-BoardPrerequisites)
    if ($errs.Count -gt 0) { throw ($errs -join ' ') }
    $cs = Initialize-EnvBoardSecret -Path $secretsPath -Name $Name
    Write-Host "Read-only user $($script:BoardUser) ready on database app (connection string in the secrets file under 'board')."
    $url = Start-EnvBoard -Name $Name -ConnectionString $cs -Port $BoardPort
    $cs = $null
}
catch {
    Write-Host "ERROR: $($_.Exception.Message)"
    exit 1
}
Write-Host "Runtime board: $url   (this machine only, no login; read-only user $($script:BoardUser))"
Write-Host "Stop it: .\eng\azure\Show-AzureBoard.ps1 -Name $Name -Stop   (Stop-AzureEnv.ps1 stops it too)"
exit 0
