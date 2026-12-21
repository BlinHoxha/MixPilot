<#
.SYNOPSIS
  Restores a backup made by Backup-Database.ps1 into a NEW database (task MP-REL-006).

.DESCRIPTION
  WARNING: port 5432 and the database name 'mixpilot' may be your existing database; both are refused.

  WARNING: restoring runs the SQL stored in the archive with the privileges of the PostgreSQL role you name (-User). A
  manipulated or untrusted archive can alter or delete anything that role may: objects, data and whole databases it
  owns, including the source database. Nothing here contains or checks that SQL, and the checksums do not authenticate
  the archive or its origin. Restore only backups you created with Backup-Database.ps1 and kept under your control.
  Restoring a downloaded or externally supplied archive is not allowed in v0.1.

  This script's own commands only create. They never drop, replace or write into an existing database, and there is no
  switch that makes them do so. Switching the application to the restored database is a separate manual step.

  Order of work, each step a clear failure before the next one runs:
    1. Port 5432, a target named 'mixpilot' and system database names are refused. The host is always 127.0.0.1.
    2. The backup set must be complete (.dump, .sha256, .tables.json), the dump's SHA-256 must equal the recorded one and
       the manifest must be well formed and belong to this file.
    3. -ExpectedSystemIdentifier is required (read it with pg_controldata from your own data folder). The server must
       itself report that identifier and the named user, port and address, and the target must not exist, not even as an
       empty database.
    4. createdb, then pg_restore --no-owner --no-privileges --exit-on-error.
    5. Migration list, row count and content digest of every table are compared with the manifest.
  A failed restore exits nonzero and leaves the new, incomplete database for you to inspect and remove. The script
  itself does not change the source database or the backup files. The password comes from PGPASSWORD or PGPASSFILE only.

  Exit codes: 0 restored and verified; 1 refused or failed; 2 unexpected error.

.EXAMPLE
  $env:PGPASSWORD = '<password>'
  .\scripts\Restore-Database.ps1 -BackupFile <path to .dump> -TargetDatabase mixpilot_restored -Port 55442 -User mixpilot_app -ExpectedSystemIdentifier <number>
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory)][string]$BackupFile,
    [Parameter(Mandatory)][string]$TargetDatabase,
    [Parameter(Mandatory)][ValidateRange(1024, 65535)][int]$Port,
    [Parameter(Mandatory)][string]$User,
    [string]$PostgresBin = 'C:\Program Files\PostgreSQL\17\bin',
    [string]$ExpectedSystemIdentifier
)

$ErrorActionPreference = 'Stop'

function Stop-Restore([string]$Message) { Write-Output "RESTORE REFUSED: $Message"; exit 1 }

try {
    if ($User -notmatch '^[A-Za-z_][A-Za-z0-9_]{0,62}$') { Stop-Restore 'the user name may contain only letters, digits and underscores.' }
    $DatabaseHost = '127.0.0.1'   # not a parameter
    if (@('postgres', 'template0', 'template1') -contains $TargetDatabase) { Stop-Restore 'a PostgreSQL system database can never be a restore target.' }
    foreach ($name in @('PGHOST', 'PGHOSTADDR', 'PGPORT', 'PGDATABASE', 'PGUSER', 'PGSERVICE', 'PGSERVICEFILE', 'PGOPTIONS')) { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
    # ---- 1. the real-database guard -----------------------------------------------------------------------------
    if ($Port -eq 5432 -or $TargetDatabase -ieq 'mixpilot') {
        Stop-Restore "port 5432 and a target named 'mixpilot' are not supported: they are the defaults of an existing installation. Nothing was contacted."
    }
    if ($TargetDatabase -notmatch '^[A-Za-z_][A-Za-z0-9_]{0,62}$') { Stop-Restore 'the target database name may contain only letters, digits and underscores (at most 63 characters, not starting with a digit).' }
    if ($ExpectedSystemIdentifier -notmatch '^\d{1,20}$') { Stop-Restore '-ExpectedSystemIdentifier is required: read it with pg_controldata from your own data folder (docs/local-setup.md). Nothing was contacted.' }
    if ([string]::IsNullOrWhiteSpace($env:PGPASSWORD) -and [string]::IsNullOrWhiteSpace($env:PGPASSFILE)) {
        Stop-Restore 'set PGPASSWORD (or PGPASSFILE) in this process; the password is never accepted as a parameter.'
    }
    $psql = Join-Path $PostgresBin 'psql.exe'; $createdb = Join-Path $PostgresBin 'createdb.exe'; $pgRestore = Join-Path $PostgresBin 'pg_restore.exe'
    foreach ($tool in @($psql, $createdb, $pgRestore)) { if (-not (Test-Path -LiteralPath $tool -PathType Leaf)) { Stop-Restore "PostgreSQL tool not found: $tool" } }

    # ---- 2. the backup set and its checksum ---------------------------------------------------------------------
    $dump = [IO.Path]::GetFullPath($BackupFile)
    foreach ($part in @($dump, "$dump.sha256", "$dump.tables.json")) { if (-not (Test-Path -LiteralPath $part -PathType Leaf)) { Stop-Restore "the backup set is incomplete, missing: $part" } }
    $recorded = ((Get-Content -LiteralPath "$dump.sha256" -TotalCount 1) -split '\s+')[0].ToLowerInvariant()
    $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $dump).Hash.ToLowerInvariant()
    if ($recorded -ne $actual) { Stop-Restore 'the dump file does not match its recorded SHA-256 (changed, truncated or corrupted); nothing was restored.' }
    $manifest = Get-Content -LiteralPath "$dump.tables.json" -Raw | ConvertFrom-Json
    if ($manifest.sha256 -ne $actual) { Stop-Restore 'the manifest does not belong to this dump file.' }
    if ($manifest.format -ne 2) { Stop-Restore 'the manifest format is not the one this script reads.' }
    if ($manifest.dumpFile -cne [IO.Path]::GetFileName($dump)) { Stop-Restore 'the manifest names another dump file.' }
    if ([string]$manifest.sourceDatabase -notmatch '^[A-Za-z_][A-Za-z0-9_]{0,62}$') { Stop-Restore 'the manifest names no valid source database.' }
    $recordedMigrations = @($manifest.migrations | Where-Object { $null -ne $_ })
    foreach ($migration in $recordedMigrations) { if ([string]$migration -notmatch '^\d{14}_[A-Za-z0-9_]+$') { Stop-Restore 'the manifest holds a malformed migration name.' } }
    if ($null -eq $manifest.tables -or @($manifest.tables.PSObject.Properties).Count -eq 0) { Stop-Restore 'the manifest lists no tables.' }
    # table names are put into SQL below: accept plain or double-quoted schema.table names of letters, digits and underscores only
    foreach ($property in $manifest.tables.PSObject.Properties) {
        if ($property.Name -notmatch '^"?[A-Za-z0-9_]+"?\."?[A-Za-z0-9_]+"?$') { Stop-Restore "the manifest lists a table name that is not a plain identifier: refusing to build a query from it." }
        if ($property.Value -notmatch '^\d+\|(?:[0-9a-f]{32}|-)$') { Stop-Restore "the manifest holds a malformed digest for a table." }
    }

    # ---- 3. the target ---------------------------------------------------------------------------------------------
    function Invoke-Sql([string]$Database, [string]$Sql) {
        $out = @($Sql | & $psql -X -A -t -q -w -v ON_ERROR_STOP=1 -h $DatabaseHost -p $Port -U $User -d $Database -f -)
        $script:sqlExit = $LASTEXITCODE
        return @($out | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() })
    }
    $identity = [string](@(Invoke-Sql 'postgres' "select current_database() || '|' || current_user || '|' || current_setting('port') || '|' || coalesce(host(inet_server_addr()), '') || '|' || (select system_identifier::text from pg_control_system());") | Select-Object -First 1)
    if ($script:sqlExit -ne 0) { Stop-Restore 'the server could not be queried (is it running on that port, and are the user and password right?).' }
    $f = $identity.Split('|')
    if ($f.Count -ne 5 -or $f[0] -cne 'postgres' -or $f[1] -cne $User -or $f[2] -cne "$Port" -or $f[3] -cne '127.0.0.1' -or $f[4] -notmatch '^\d+$') {
        Stop-Restore 'the server that answers is not the named target (it reports user, port or address differently). Port forwarding is not supported.'
    }
    if ($f[4] -cne $ExpectedSystemIdentifier) { Stop-Restore 'the cluster that answers does not have the expected system identifier.' }
    Write-Output "target verified: 127.0.0.1:$Port, user $User, cluster $($f[4])"
    $exists = [string](@(Invoke-Sql 'postgres' "select 1 from pg_database where lower(datname) = lower('$TargetDatabase');") | Select-Object -First 1)
    if ($script:sqlExit -ne 0) { Stop-Restore 'the database list could not be read.' }
    if ($exists -eq '1') { Stop-Restore "the database '$TargetDatabase' already exists. Restore only creates new databases; choose another name." }
    if ($TargetDatabase -ieq $manifest.sourceDatabase) { Stop-Restore "the target has the name of the source database ('$($manifest.sourceDatabase)'); restore into a differently named database." }

    # ---- 4. create and restore --------------------------------------------------------------------------------------
    Write-Output "WARNING: the SQL in this archive now runs with the privileges of role '$User'. Restore only a backup you created and kept under your control."
    & $createdb -w -h $DatabaseHost -p $Port -U $User -T template0 -E UTF8 $TargetDatabase
    if ($LASTEXITCODE -ne 0) { Stop-Restore "the database '$TargetDatabase' could not be created; nothing was restored." }
    & $pgRestore -w --no-owner --no-privileges --exit-on-error -h $DatabaseHost -p $Port -U $User -d $TargetDatabase $dump
    if ($LASTEXITCODE -ne 0) {
        Write-Output "RESTORE FAILED: pg_restore stopped. The new database '$TargetDatabase', created by this run, is incomplete: do not use it. The script itself changed neither the source database nor the backup; SQL from an untrusted archive is not contained."
        exit 1
    }

    # ---- 5. verify every table ---------------------------------------------------------------------------------------
    $env:PGOPTIONS = '-c timezone=UTC -c datestyle=ISO,YMD -c extra_float_digits=3 -c intervalstyle=iso_8601'
    $differences = @(); $checked = 0; $rows = 0
    foreach ($property in $manifest.tables.PSObject.Properties) {
        $name = $property.Name
        $digest = [string](@(Invoke-Sql $TargetDatabase "select count(*) || '|' || coalesce(md5(string_agg(md5(x::text), '' order by md5(x::text))), '-') from $name x;") | Select-Object -First 1)
        if ($script:sqlExit -ne 0) { $differences += "$name (not readable in the restored database)"; continue }
        $checked++
        if ($digest.Trim() -ne $property.Value) { $differences += "$name (expected $($property.Value.Split('|')[0]) rows, found $($digest.Split('|')[0]))" } else { $rows += [int64]($digest.Split('|')[0]) }
    }
    $present = @(Invoke-Sql $TargetDatabase "select quote_ident(schemaname) || '.' || quote_ident(tablename) from pg_tables where schemaname not in ('pg_catalog','information_schema');")
    if ($script:sqlExit -ne 0) { Stop-Restore 'the restored table list could not be read; do not use the restored database.' }
    $known = @($manifest.tables.PSObject.Properties | ForEach-Object { $_.Name })
    foreach ($extra in @($present | Where-Object { $known -notcontains $_.Trim() })) { $differences += "$($extra.Trim()) (a table that is not in the backup)" }
    if ($recordedMigrations.Count -gt 0) {
        $restored = @(Invoke-Sql $TargetDatabase 'select "MigrationId" from public."__EFMigrationsHistory" order by "MigrationId";')
        if ($script:sqlExit -ne 0 -or ($restored -join '|') -cne ($recordedMigrations -join '|')) { $differences += 'the migration history (not the one the manifest records)' }
    }
    if ($differences.Count -gt 0) {
        Write-Output "RESTORE FAILED: the restored data differs from the backup in $($differences.Count) table(s):"
        $differences | ForEach-Object { Write-Output "  $_" }
        Write-Output "The database '$TargetDatabase' was left in place; do not use it."
        exit 1
    }
    Write-Output "RESTORE OK: '$TargetDatabase' holds $checked tables and $rows rows, every row count and content digest equals the backup."
    exit 0
}
catch {
    Write-Output ("RESTORE ERROR: {0}" -f $_.Exception.Message)
    exit 2
}
finally {
    Remove-Item Env:PGOPTIONS -ErrorAction SilentlyContinue
}
