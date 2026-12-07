<#
.SYNOPSIS
  Fixed, read-only SELECTs against the task database of an on-demand Azure environment (-Target azure). Windows PowerShell 5.1.
.DESCRIPTION
  Reads appDatabase.connectionString from the environment's secrets file and uses it in this process only: it is never printed,
  written, or handed to another process. Prints one JSON object: { ok: true, ... } or { ok: false, number, error } (exit 1).
  It reads the schema mcptasks: finished_tasks, active_tasks and instances; never the request columns; it changes nothing.
.PARAMETER Action
  clock     : offsetMs = database clock (SYSUTCDATETIME) minus this machine's clock.
  instances : the rows of mcptasks.instances (id, replica name from the labels, state).
  tasks     : the active and finished rows of the tasks in -TaskIds.
  recent    : the newest finished tasks and the active ones (for testing by hand; -AsTable prints a table).
.PARAMETER SecretsFile
  .secrets\azure-env-<name>.json
.PARAMETER TaskIds
  With -Action tasks: task ids as the Inspector shows them (32 hex digits), separated by commas.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('clock', 'instances', 'tasks', 'recent')][string]$Action,
    [Parameter(Mandatory)][string]$SecretsFile,
    [string]$TaskIds = '',
    [switch]$AsTable
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = New-Object Text.UTF8Encoding($false) } catch { }
$script:hidden = @()

function Stop-WithError([string]$Message, [int]$Number = 0) {
    foreach ($h in $script:hidden) { if ($h) { $Message = $Message.Replace($h, '***') } }
    [ordered]@{ ok = $false; number = $Number; error = $Message } | ConvertTo-Json -Compress
    exit 1
}

# --- input: checked before anything is read or connected --------------------------------------------------------------------
$ids = @()
if ($Action -eq 'tasks') {
    $parts = @($TaskIds -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($parts.Count -eq 0 -or $parts.Count -gt 500) { Stop-WithError '-TaskIds needs 1 to 500 task ids.' }
    foreach ($p in $parts) {
        if ($p -notmatch '^[0-9a-fA-F]{32}$') { Stop-WithError 'A task id is not 32 hex digits.' }
        $ids += [guid]::ParseExact($p, 'N')
    }
}

# The messages of the two steps below are fixed text: parser errors can quote the file or the connection string.
$connectionString = ''
try { $connectionString = [string](Get-Content -LiteralPath $SecretsFile -Raw | ConvertFrom-Json).appDatabase.connectionString }
catch { Stop-WithError 'The secrets file cannot be read as JSON.' }
if (-not $connectionString) { Stop-WithError 'The secrets file has no appDatabase.connectionString (the environment needs the profile hosting).' }
$connection = $null
try {
    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($connectionString)
    $script:hidden = @($connectionString, $builder.Password)
    $connection = New-Object System.Data.SqlClient.SqlConnection($connectionString)
} catch { Stop-WithError 'The connection string in the secrets file is not valid.' }

function Get-Value($Reader, [string]$Column) {
    $i = $Reader.GetOrdinal($Column)
    if ($Reader.IsDBNull($i)) { return $null }
    return $Reader.GetValue($i)
}

function Get-ReplicaName($Labels) {
    if (-not $Labels) { return $null }
    try { return [string]($Labels | ConvertFrom-Json).name } catch { return $null }
}

function Read-Rows([string]$Sql, [guid[]]$Parameters = @()) {
    $command = $connection.CreateCommand()
    $command.CommandTimeout = 30
    $command.CommandText = $Sql
    for ($i = 0; $i -lt $Parameters.Count; $i++) {
        $p = $command.Parameters.Add("@t$i", [System.Data.SqlDbType]::UniqueIdentifier)
        $p.Value = $Parameters[$i]
    }
    $reader = $command.ExecuteReader()
    try {
        $epoch = New-Object DateTime(1970, 1, 1)
        while ($reader.Read()) {
            $ended = Get-Value $reader 'ended_at'          # datetime2 holding UTC
            $result = Get-Value $reader 'result'
            $text = $null
            if ($null -ne $result) { $text = [Text.Encoding]::UTF8.GetString([byte[]]$result); if ($text.Length -gt 4000) { $text = $text.Substring(0, 4000) } }
            $instance = Get-Value $reader 'instance_id'
            [ordered]@{
                place      = [string](Get-Value $reader 'place')
                taskId     = ([guid](Get-Value $reader 'task_id')).ToString('N')
                owner      = [string](Get-Value $reader 'owner_subject')
                instanceId = $(if ($null -ne $instance) { ([guid]$instance).ToString('N') } else { $null })
                instance   = Get-ReplicaName (Get-Value $reader 'labels')
                tool       = [string](Get-Value $reader 'tool_name')
                status     = [string](Get-Value $reader 'status')
                reason     = [string](Get-Value $reader 'terminal_reason')
                message    = [string](Get-Value $reader 'status_message')
                endedAtMs  = $(if ($null -ne $ended) { [long](([datetime]$ended) - $epoch).TotalMilliseconds } else { $null })
                result     = $text
            }
        }
    } finally { $reader.Close() }
}

$finished = @'
SELECT {top} N'finished' AS place, t.task_id, t.owner_subject, t.instance_id, i.labels, t.tool_name, t.status,
       t.terminal_reason, t.status_message, t.ended_at, t.result
FROM mcptasks.finished_tasks AS t LEFT JOIN mcptasks.instances AS i ON i.instance_id = t.instance_id
'@
$active = @'
SELECT {top} N'active' AS place, t.task_id, t.owner_subject, t.instance_id, i.labels, t.tool_name, t.status,
       CAST(NULL AS nvarchar(16)) AS terminal_reason, t.status_message, CAST(NULL AS datetime2(6)) AS ended_at,
       CAST(NULL AS varbinary(max)) AS result
FROM mcptasks.active_tasks AS t LEFT JOIN mcptasks.instances AS i ON i.instance_id = t.instance_id
'@

try {
    $connection.Open()
    $answer = [ordered]@{ ok = $true }
    switch ($Action) {
        'clock' {
            $command = $connection.CreateCommand()
            $command.CommandText = 'SELECT SYSUTCDATETIME()'
            $before = [DateTime]::UtcNow
            $database = [datetime]$command.ExecuteScalar()
            $after = [DateTime]::UtcNow
            $middle = $before.AddTicks([long](($after - $before).Ticks / 2))
            $answer.offsetMs = [long]($database - $middle).TotalMilliseconds
        }
        'instances' {
            $command = $connection.CreateCommand()
            $command.CommandText = 'SELECT instance_id, labels, state FROM mcptasks.instances'
            $reader = $command.ExecuteReader()
            $rows = @(try {
                while ($reader.Read()) {
                    [ordered]@{ instanceId = ([guid](Get-Value $reader 'instance_id')).ToString('N'); instance = Get-ReplicaName (Get-Value $reader 'labels'); state = [string](Get-Value $reader 'state') }
                }
            } finally { $reader.Close() })
            $answer.rows = $rows
        }
        'tasks' {
            $in = (0..($ids.Count - 1) | ForEach-Object { "@t$_" }) -join ', '     # parameter names only; the ids go as parameters
            $sql = $finished.Replace('{top}', '') + " WHERE t.task_id IN ($in) UNION ALL " + $active.Replace('{top}', '') + " WHERE t.task_id IN ($in)"
            $answer.rows = @(Read-Rows $sql $ids)
        }
        'recent' {
            $newest = $finished.Replace('{top}', 'TOP (60)') + ' ORDER BY t.delete_after DESC, t.seq DESC'
            $running = $active.Replace('{top}', 'TOP (60)') + ' ORDER BY t.seq DESC'
            $answer.rows = @(Read-Rows $running) + @(Read-Rows $newest)
        }
    }
} catch {
    $e = $_.Exception
    while ($e -and -not ($e -is [System.Data.SqlClient.SqlException])) { $e = $e.InnerException }
    if ($e) { Stop-WithError $e.Message $e.Number }
    Stop-WithError $_.Exception.GetBaseException().Message
} finally { $connection.Dispose() }

if ($AsTable -and $Action -eq 'recent') {
    $answer.rows | ForEach-Object { New-Object psobject -Property $_ } |
        Format-Table place, owner, tool, status, reason, instance, taskId, message, result -AutoSize -Wrap | Out-String -Width 200
} else { $answer | ConvertTo-Json -Compress -Depth 5 }
exit 0
