<# Installs the test tools into this folder (the Start script does this automatically on first use). #>
[CmdletBinding()] param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
Install-Dependencies
Write-Step 'Tools installed.'
