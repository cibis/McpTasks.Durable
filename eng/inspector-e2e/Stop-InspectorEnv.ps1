<# Removes the local test environment: Inspector processes, browser helper, containers, volumes, the OAuth parts (-WithAuth); verifies nothing is left.
   After an Azure run (-Target azure) it removes only the local Inspector processes and state; it never touches Azure (it prints how to drop the environment). #>
[CmdletBinding()] param()
$ErrorActionPreference = 'Continue'
. (Join-Path $PSScriptRoot 'lib.ps1')
$ok = Stop-Environment
exit $(if ($ok) { 0 } else { 1 })
