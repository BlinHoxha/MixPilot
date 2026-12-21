<#
.SYNOPSIS
  Backs up one PostgreSQL database of a local MixPilot setup (task MP-REL-006). Stop the API before a backup.

.DESCRIPTION
  WARNING: port 5432 and the database name 'mixpilot' may be your existing database.

  Writes <Database>-<timestamp>-<id>.dump (pg_dump -Fc --no-owner --no-privileges), a .sha256 file and a .tables.json
  manifest (per table row count and an order-independent content digest) into the backup folder.

  Safety rules, each a clear failure before anything is written:
    - Port 5432 and the database name 'mixpilot' are refused; there is no switch that allows them.
    - The host is always 127.0.0.1, and the server must itself report the named database, user, port, address and
      cluster system identifier. -ExpectedSystemIdentifier is required: read it with pg_controldata from your own data
      folder. A different port or name does not prove that a database is safe or yours.
    - Database and user names are plain identifiers (no libpq connection strings).
    - The backup folder must be on a local drive: no network path, substituted drive, junction or symbolic link.
    - The backup folder must not lie inside any Git repository or inside the PostgreSQL data directory.
    - An existing backup folder must grant access only to the current user, SYSTEM and Administrators; a new folder is
      created with exactly that ACL and the result is verified.
    - The password is never a parameter: set PGPASSWORD (or PGPASSFILE) in this process. Nothing secret is printed,
      logged or stored; the manifest holds table names, counts and digests only.
  Nothing is deleted. Older backups stay where they are (the caller decides about retention).

  Exit codes: 0 backed up; 1 refused or failed; 2 unexpected error.

.EXAMPLE
  $env:PGPASSWORD = '<password of the test user>'
  .\scripts\Backup-Database.ps1 -Database mixpilot_local -Port 55442 -User mixpilot_app -ExpectedSystemIdentifier <number>
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory)][string]$Database,
    [Parameter(Mandatory)][ValidateRange(1024, 65535)][int]$Port,
    [Parameter(Mandatory)][string]$User,
    [string]$BackupFolder = (Join-Path $env:LOCALAPPDATA 'MixPilot\backups'),
    [string]$PostgresBin = 'C:\Program Files\PostgreSQL\17\bin',
    [string]$PostgresDataDirectory,
    [string]$ExpectedSystemIdentifier
)

$ErrorActionPreference = 'Stop'

function Stop-Backup([string]$Message) { Write-Output "BACKUP REFUSED: $Message"; exit 1 }

function Test-InsidePath([string]$Path, [string]$Root) {
    $p = [IO.Path]::GetFullPath($Path).TrimEnd('\') + '\'
    $r = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    return $p.StartsWith($r, [StringComparison]::OrdinalIgnoreCase)
}

function Test-InsideGitRepository([string]$Path) {
    $d = New-Object IO.DirectoryInfo ([IO.Path]::GetFullPath($Path))
    while ($null -ne $d) {
        if (Test-Path -LiteralPath (Join-Path $d.FullName '.git')) { return $true }
        $d = $d.Parent
    }
    return $false
}

# Returns $null when the folder grants access only to the allowed principals, otherwise a short description.
function Get-AclProblem([string]$Folder) {
    # compared by security identifier: account names are localized. S-1-5-18 is SYSTEM, S-1-5-32-544 Administrators.
    $allowed = @([Security.Principal.WindowsIdentity]::GetCurrent().User.Value, 'S-1-5-18', 'S-1-5-32-544')
    foreach ($rule in (Get-Acl -LiteralPath $Folder).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        $who = $rule.IdentityReference.Value
        if ($allowed -notcontains $who) { return "the folder grants access to the identity $who" }
    }
    return $null
}

try {
    foreach ($identifier in @($Database, $User)) { if ($identifier -notmatch '^[A-Za-z_][A-Za-z0-9_]{0,62}$') { Stop-Backup 'database and user names may contain only letters, digits and underscores.' } }
    $DatabaseHost = '127.0.0.1'   # not a parameter
    foreach ($name in @('PGHOST', 'PGHOSTADDR', 'PGPORT', 'PGDATABASE', 'PGUSER', 'PGSERVICE', 'PGSERVICEFILE', 'PGOPTIONS')) { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
    # ---- 1. the real-database guard -----------------------------------------------------------------------------
    if ($Port -eq 5432 -or $Database -ieq 'mixpilot') {
        Stop-Backup "port 5432 and the database name 'mixpilot' are not supported: they are the defaults of an existing installation. Nothing was contacted."
    }
    if ($ExpectedSystemIdentifier -notmatch '^\d{1,20}$') { Stop-Backup '-ExpectedSystemIdentifier is required: read it with pg_controldata from your own data folder (docs/local-setup.md). Nothing was contacted.' }
    if ([string]::IsNullOrWhiteSpace($env:PGPASSWORD) -and [string]::IsNullOrWhiteSpace($env:PGPASSFILE)) {
        Stop-Backup 'set PGPASSWORD (or PGPASSFILE) in this process; the password is never accepted as a parameter.'
    }
    $pgDump = Join-Path $PostgresBin 'pg_dump.exe'
    $psql = Join-Path $PostgresBin 'psql.exe'
    foreach ($tool in @($pgDump, $psql)) { if (-not (Test-Path -LiteralPath $tool -PathType Leaf)) { Stop-Backup "PostgreSQL tool not found: $tool" } }

    # ---- 2. the backup folder guards ----------------------------------------------------------------------------
    $folder = [IO.Path]::GetFullPath($BackupFolder)
    if (Test-InsideGitRepository $folder) { Stop-Backup "the backup folder '$folder' lies inside a Git repository." }
    if ($folder.StartsWith('\\')) { Stop-Backup 'the backup folder must be on a local drive, not a network or device path.' }
    $drive = [IO.Path]::GetPathRoot($folder)
    if ((New-Object IO.DriveInfo $drive).DriveType -eq [IO.DriveType]::Network) { Stop-Backup 'the backup folder must be on a local drive, not a mapped network drive.' }
    if (@(& subst.exe | Where-Object { $_.StartsWith($drive, [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) { Stop-Backup 'the backup folder is on a substituted drive, which hides where it really is.' }
    $walk = New-Object IO.DirectoryInfo $folder
    while ($null -ne $walk) {
        if ($walk.Exists -and ($walk.Attributes -band [IO.FileAttributes]::ReparsePoint)) { Stop-Backup "the backup folder passes through a junction or symbolic link: $($walk.FullName)" }
        $walk = $walk.Parent
    }
    function Invoke-Sql([string]$Sql) {
        $out = @($Sql | & $psql -X -A -t -q -w -v ON_ERROR_STOP=1 -h $DatabaseHost -p $Port -U $User -d $Database -f -)
        if ($LASTEXITCODE -ne 0) { throw 'a query failed (see the psql message above).' }
        return @($out | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() })
    }
    $identity = $null
    try { $identity = [string](@(Invoke-Sql "select current_database() || '|' || current_user || '|' || current_setting('port') || '|' || coalesce(host(inet_server_addr()), '') || '|' || (select system_identifier::text from pg_control_system());")[0]) }
    catch { Stop-Backup 'the server could not be queried (is it running, and are the database, user and password right?).' }
    $f = $identity.Split('|')
    if ($f.Count -ne 5 -or $f[0] -cne $Database -or $f[1] -cne $User -or $f[2] -cne "$Port" -or $f[3] -cne '127.0.0.1' -or $f[4] -notmatch '^\d+$') {
        Stop-Backup 'the server that answers is not the named target (it reports database, user, port or address differently). Port forwarding is not supported.'
    }
    if ($f[4] -cne $ExpectedSystemIdentifier) { Stop-Backup 'the cluster that answers does not have the expected system identifier.' }
    $systemIdentifier = $f[4]
    Write-Output "target verified: 127.0.0.1:$Port/$Database/$User, cluster $systemIdentifier"
    # fail closed: the folder is compared with the data directory the server reports, and with the given one, if any
    $dataDirectories = @()
    if (-not [string]::IsNullOrWhiteSpace($PostgresDataDirectory)) { $dataDirectories += $PostgresDataDirectory }
    try { $dataDirectories += @(Invoke-Sql "select case when pg_has_role(current_user, 'pg_read_all_settings', 'member') then current_setting('data_directory') end;") } catch { if ($dataDirectories.Count -eq 0) { Stop-Backup 'this user may not read the data directory of the server; pass -PostgresDataDirectory so the folder can be checked against it.' } }
    if ($dataDirectories.Count -eq 0) { Stop-Backup 'this user may not read the data directory of the server; pass -PostgresDataDirectory so the folder can be checked against it.' }
    foreach ($dataDir in $dataDirectories) { if (Test-InsidePath $folder $dataDir) { Stop-Backup "the backup folder '$folder' lies inside the PostgreSQL data directory." } }
    if (Test-Path -LiteralPath $folder -PathType Container) {
        $problem = Get-AclProblem $folder
        if ($null -ne $problem) { Stop-Backup "the backup folder is not private ($problem). Fix its permissions or choose another folder." }
    }
    else {
        New-Item -ItemType Directory -Path $folder | Out-Null
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        & icacls.exe $folder /inheritance:r /grant:r "*${me}:(OI)(CI)F" /grant:r '*S-1-5-18:(OI)(CI)F' /grant:r '*S-1-5-32-544:(OI)(CI)F' | Out-Null
        if ($LASTEXITCODE -ne 0) { Stop-Backup 'the permissions of the new backup folder could not be restricted.' }
        $problem = Get-AclProblem $folder
        if ($null -ne $problem) { Stop-Backup "the new backup folder is not private ($problem)." }
    }

    # ---- 3. the dump ----------------------------------------------------------------------------------------------
    $stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')
    $id = [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $dump = Join-Path $folder "$Database-$stamp-$id.dump"
    if (Test-Path -LiteralPath $dump) { Stop-Backup "the backup file already exists: $dump" }
    & $pgDump -w -Fc --no-owner --no-privileges -h $DatabaseHost -p $Port -U $User -d $Database -f $dump
    if ($LASTEXITCODE -ne 0) {
        if (Test-Path -LiteralPath $dump) { Remove-Item -LiteralPath $dump }   # only the incomplete file this run created
        Stop-Backup 'pg_dump failed; no backup was kept.'
    }

    # ---- 4. checksum and table digests ----------------------------------------------------------------------------
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $dump).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$dump.sha256", "$hash *$([IO.Path]::GetFileName($dump))`n", (New-Object Text.UTF8Encoding $false))
    $env:PGOPTIONS = '-c timezone=UTC -c datestyle=ISO,YMD -c extra_float_digits=3 -c intervalstyle=iso_8601'   # same text form on both sides
    $names = @(Invoke-Sql "select quote_ident(schemaname) || '.' || quote_ident(tablename) from pg_tables where schemaname not in ('pg_catalog','information_schema') order by 1;")
    $tables = [ordered]@{}
    foreach ($name in $names) {
        $tables[$name] = [string](@(Invoke-Sql "select count(*) || '|' || coalesce(md5(string_agg(md5(x::text), '' order by md5(x::text))), '-') from $name x;")[0])
    }
    $migrations = @()
    if (@(Invoke-Sql "select to_regclass('public.""__EFMigrationsHistory""') is not null;")[0] -eq 't') {
        $migrations = @(Invoke-Sql 'select "MigrationId" from public."__EFMigrationsHistory" order by "MigrationId";' | ForEach-Object { [string]$_ })
    }
    $toolVersion = (& $pgDump --version) | Select-Object -First 1
    $manifest = [ordered]@{ format = 2; sourceDatabase = $Database; sourceSystemIdentifier = $systemIdentifier; createdUtc = (Get-Date).ToUniversalTime().ToString('o'); tool = $toolVersion; dumpFile = [IO.Path]::GetFileName($dump); sha256 = $hash; migrations = $migrations; tables = $tables }
    [IO.File]::WriteAllText("$dump.tables.json", ($manifest | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding $false))

    $rows = 0; foreach ($v in $tables.Values) { $rows += [int64]($v.Split('|')[0]) }
    $size = (Get-Item -LiteralPath $dump).Length
    $count = @(Get-ChildItem -LiteralPath $folder -Filter '*.dump' -File).Count
    Write-Output "BACKUP OK: $dump"
    Write-Output "  size $size bytes, sha256 $hash, $($tables.Count) tables, $rows rows, $($migrations.Count) migrations recorded"
    Write-Output "  $count backup(s) now in the folder; nothing is deleted automatically (keep the last five by hand)"
    exit 0
}
catch {
    Write-Output ("BACKUP ERROR: {0}" -f $_.Exception.Message)
    exit 2
}
finally {
    Remove-Item Env:PGOPTIONS -ErrorAction SilentlyContinue
}
