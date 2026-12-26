<#
.SYNOPSIS
  Puts a backup in the place of the present database of BearFrame Tickets.
.DESCRIPTION
  First the backup is restored into a second database and brought to this version there, while everything goes on running.
  Only if that works, the server is stopped and the two databases change their names, both or none. If anything fails, the
  present tickets are still there. The database that was replaced stays under the name ticketweave_before_ and a time, until
  you delete it. This script never deletes one that was in use. Only one restore at a time can run for an installation.

  A backup can run commands in the database container. Use only backups that you made yourself.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\restore.ps1 -Backup .\artifacts\ticketweave.dump
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Backup)
$ErrorActionPreference = 'Stop'
# Names of its own for each run, so that what is left of a run that was killed cannot get in the way.
$id = Get-Date -Format yyyyMMdd_HHmmss
$now = 'ticketweave'; $trial = "ticketweave_trial_$id"; $before = "ticketweave_before_$id"
$copy = "/tmp/tw-restore-$id.dump"
$unchanged = 'Nothing was replaced. The present tickets are still there.'

# A new PowerShell does not begin in a folder with [ or ] in its name. Windows still knows which one it was.
if (-not (Test-Path -LiteralPath $Backup) -and -not [IO.Path]::IsPathRooted($Backup)) { $Backup = Join-Path ([Environment]::CurrentDirectory) $Backup }
if (-not (Test-Path -LiteralPath $Backup -PathType Leaf)) { throw "There is no file $Backup. $unchanged" }
$file = (Resolve-Path -LiteralPath $Backup).ProviderPath
$stream = [IO.File]::OpenRead($file)
try { $start = New-Object byte[] 5; $read = $stream.Read($start, 0, 5) } finally { $stream.Dispose() }
if ($read -ne 5 -or [Text.Encoding]::ASCII.GetString($start) -cne 'PGDMP') { throw "$file is not a backup made with pg_dump -Fc. $unchanged" }

# Every command has to work. PowerShell does not stop by itself when a program reports an error.
function Invoke-Compose([string]$what) {
    & docker compose @args
    if ($LASTEXITCODE -ne 0) { throw "$what failed." }
}
function Invoke-Sql([string]$what, [string]$database, [string[]]$sql) {
    $commands = @(@('SET client_min_messages = warning') + $sql | ForEach-Object { '-c'; $_ })
    Invoke-Compose $what exec -T db psql -U tw_owner -d $database -X -q -A -t -v ON_ERROR_STOP=1 @commands
}

# What has to be the same when the names change as it was in the backup.
function Get-Numbers { "$(Invoke-Sql 'Counting tickets and accounts' $trial "SELECT (SELECT count(*) FROM tickets) || ' tickets and ' || (SELECT count(*) FROM users WHERE NOT is_service) || ' accounts'")" }

Push-Location -LiteralPath $PSScriptRoot
$stopped = @(); $replaced = $false; $begun = $false; $lock = $null; $mine = $false
try {
    # One restore at a time for each installation, whoever starts it and from which folder. Windows gives the lock back when
    # a run ends, also when it was killed.
    $project = (Invoke-Compose 'Reading the settings' config --format json | Out-String | ConvertFrom-Json).name
    if (-not $project) { throw 'Docker does not say which installation this is.' }
    try {
        $lock = New-Object Threading.Mutex $false, "Global\ticketweave-restore-$project"
        try { $mine = $lock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $mine = $true }
    }
    catch [UnauthorizedAccessException] { } # It belongs to another user of this PC.
    if (-not $mine) { throw 'A restore is running already. Wait until it has ended.' }

    Invoke-Compose 'Starting the database' up -d --wait db
    $begun = $true

    Write-Host "1. Trying the backup in a second database. The present one is not touched. The backup is $file"
    Invoke-Compose 'Copying the backup' cp $file "db:$copy"
    # From runs that were killed. These were never in use, and the backup file is still there.
    foreach ($old in @(Invoke-Sql 'Looking for earlier trials' postgres "SELECT datname FROM pg_database WHERE datname ~ '^ticketweave_trial(_[0-9_]+)?$'")) {
        if ($old) { Invoke-Sql 'Removing an earlier trial' postgres "DROP DATABASE IF EXISTS $old WITH (FORCE)" }
    }
    Invoke-Sql 'Making the second database' postgres "CREATE DATABASE $trial"
    Invoke-Compose 'Restoring the backup' exec -T db pg_restore -U tw_owner -d $trial --no-privileges --exit-on-error --single-transaction $copy
    $people = Invoke-Sql 'Looking for accounts' $trial "SELECT count(*) FROM users WHERE role = 'Admin' AND NOT is_service"
    if ([int]"$people" -lt 1) { throw 'There is no administrator in this backup.' }
    $numbers = Get-Numbers
    # The same step as at every start. It fails for a backup from a newer version.
    Invoke-Compose 'Bringing the backup to this version' run --rm --no-deps -T -e "TicketWeave__Database=$trial" migrate
    # Otherwise a session that was ended after the backup would count again.
    Invoke-Sql 'Ending the old sessions' $trial 'DELETE FROM sessions'
    Write-Host "   It works, with $numbers."

    Write-Host '2. Stopping the server and replacing the database.'
    $stopped = @(& docker compose ps --services --status running | Where-Object { $_ -and $_ -ne 'db' })
    if ($LASTEXITCODE -ne 0) { throw 'Looking at the containers failed.' }
    if ($stopped.Count) { Invoke-Compose 'Stopping the server' stop @stopped }
    $exists = "$(Invoke-Sql 'Looking for the present database' postgres "SELECT count(*) FROM pg_database WHERE datname = '$now'")" -eq '1'
    $swap = @("SELECT count(pg_terminate_backend(pid, 5000)) FROM pg_stat_activity WHERE datname IN ('$now', '$trial')")
    if ($exists) { $swap += "ALTER DATABASE $now RENAME TO $before" }
    $swap += "ALTER DATABASE $trial RENAME TO $now"
    $last = Get-Numbers
    if ($last -ne $numbers) { throw "The second database has changed since it was filled: $numbers, and now $last." }
    # Both names change in one transaction.
    Invoke-Sql 'Replacing the database' postgres (@('BEGIN') + $swap + 'COMMIT') | Out-Null
    $replaced = $true

    Write-Host "Done, with $numbers. Now start the server as usual, for example: docker compose up -d --wait"
    if ($exists) { Write-Host "The database from before is still there as $before." }
    $kept = @(Invoke-Sql 'Looking for databases from before' postgres "SELECT datname FROM pg_database WHERE datname ~ '^ticketweave_before' ORDER BY datname" | Where-Object { $_ })
    if ($kept.Count) {
        Write-Host 'Nothing deletes these by itself. When you are sure that you do not need one any more:'
        $kept | ForEach-Object { Write-Host "  docker compose exec -T db dropdb -U tw_owner $_" }
    }
}
catch {
    if ($replaced) { throw }
    throw "$($_.Exception.Message) $unchanged"
}
finally {
    # Whatever fails here must not hide the reason above.
    $ErrorActionPreference = 'Continue'
    if ($begun) {
        & docker compose exec -T db sh -c 'rm -f /tmp/tw-restore*.dump'
        if (-not $replaced) { & docker compose exec -T db dropdb -U tw_owner --if-exists --force $trial }
    }
    if (-not $replaced -and $stopped.Count) { & docker compose start @stopped }
    if ($mine) { $lock.ReleaseMutex() }
    if ($lock) { $lock.Dispose() }
    Pop-Location
}
