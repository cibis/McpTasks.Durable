<# Deletes report folders (videos and traces, about 100 MB each) older than the given number of days. #>
[CmdletBinding()]
param([int]$OlderThanDays = 7, [switch]$All)
$reports = Join-Path $PSScriptRoot 'reports'
if (-not (Test-Path $reports)) { Write-Host 'No reports.'; return }
$limit = (Get-Date).AddDays(-$OlderThanDays)
$old = Get-ChildItem $reports -Directory | Where-Object { $All -or $_.LastWriteTime -lt $limit }
foreach ($d in $old) { Remove-Item $d.FullName -Recurse -Force; Write-Host "Removed $($d.Name)" }
if (-not $old) { Write-Host 'Nothing to remove.' }
