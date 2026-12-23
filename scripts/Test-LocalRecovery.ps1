<#
.SYNOPSIS
  Rehearses start, migrations, backup and restore on a PostgreSQL cluster that this run creates (task MP-REL-006).

.DESCRIPTION
  WARNING: port 5432 and any ConnectionStrings__MixPilot already set in your environment may be your existing database. This drill never uses
  them: it runs initdb in a new folder, binds 127.0.0.1 on a random port, uses random credentials and, before every
  step that writes, proves that the server answering is that cluster (cluster name, data directory, port, system
  identifier and listen address). If the proof fails, the drill stops.

  It never reads or writes %LOCALAPPDATA%\MixPilot\backups: every backup goes to a folder inside the rehearsal root.
  At the end it stops the API and the server it started and removes only its own data folder and password files. The
  report, the server log and the backups stay in the rehearsal root; delete that folder yourself.

  The routine scripts cannot prove that a database is disposable; only this drill can, because it creates its own.

  Needs the sibling Framework and AI-Framework checkouts (as the build does) and PostgreSQL 17 binaries. Run it from a
  checkout in which no API started by Start-Local.ps1 is running.

  Exit codes: 0 every check passed; 1 a check or safety rule failed; 2 unexpected error.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-LocalRecovery.ps1
#>
[CmdletBinding()]
param(
    [string]$PostgresBin = 'C:\Program Files\PostgreSQL\17\bin',
    [string]$RootParent = $env:TEMP
)

$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$startScript = Join-Path $PSScriptRoot 'Start-Local.ps1'
$backupScript = Join-Path $PSScriptRoot 'Backup-Database.ps1'
$restoreScript = Join-Path $PSScriptRoot 'Restore-Database.ps1'
$importScript = Join-Path $PSScriptRoot 'Import-SampleLibrary.ps1'
$stateFile = Join-Path $repository '.local\start-local.state'

$id = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$root = [IO.Path]::GetFullPath((Join-Path $RootParent "mpd-$id"))
$data = Join-Path $root 'data'
$clusterName = "mpdrill-$id"
$user = "drill_$id"
$source = "drill_src_$id"
$target = "drill_dst_$id"
$script:failed = 0; $script:passed = 0
$report = New-Object Collections.Generic.List[string]
$password = $null; $port = 0; $systemIdentifier = $null; $serverStarted = $false; $apiStarted = $false

function Note([string]$Text) { Write-Output $Text; $report.Add($Text) }
function Check([string]$Name, [bool]$Ok, [string]$Detail = '') {
    if ($Ok) { $script:passed++; $line = "PASS $Name" } else { $script:failed++; $line = "FAIL $Name" }
    if ($Detail) { $line = "$line :: $Detail" }
    if ($password) { $line = $line.Replace($password, '<secret>') }
    Write-Output $line; $report.Add($line)
}
# Runs a script in a child process and returns its exit code and output.
function Invoke-Script([string]$Path, [string[]]$Arguments = @(), [switch]$NoIdentifier) {
    # the three routine scripts require the cluster identifier; it comes from pg_controldata of this run's data folder
    if (-not $NoIdentifier -and @($startScript, $backupScript, $restoreScript) -contains $Path -and $Arguments -notcontains '-ExpectedSystemIdentifier') { $Arguments = @($Arguments) + @('-ExpectedSystemIdentifier', $systemIdentifier) }
    $out = @(& powershell.exe -NoProfile -ExecutionPolicy Bypass -File $Path @Arguments)
    $code = $LASTEXITCODE
    $text = ($out -join "`n")
    if ($password -and $text.Contains($password)) { $script:failed++; $report.Add("FAIL a script printed the password: $Path"); $text = $text.Replace($password, '<secret>') }
    $last = @($out | Where-Object { $_ -match '(REFUSED|FAILED|ERROR|\bOK\b)' }) | Select-Object -Last 1
    if (-not $last) { $last = @($out) | Select-Object -Last 1 }
    return [pscustomobject]@{ Exit = $code; Text = $text; Last = [string]$last }
}
function Expect([string]$Name, $Result, [int]$Exit, [string]$Pattern) {
    Check $Name ($Result.Exit -eq $Exit -and $Result.Text -match $Pattern) "exit $($Result.Exit): $($Result.Last)"
}
function Get-Connection([string]$Database) { "Host=127.0.0.1;Port=$port;Database=$Database;Username=$user;Password=$password" }
function Invoke-Start([string]$Connection, [string[]]$Arguments = @(), [string]$Script = $startScript) {
    if ($Connection) { $env:MIXPILOT_LOCAL_CONNECTION = $Connection } else { Remove-Item Env:MIXPILOT_LOCAL_CONNECTION -ErrorAction SilentlyContinue }
    try { return Invoke-Script $Script (@('-PostgresBin', $PostgresBin) + $Arguments) } finally { Remove-Item Env:MIXPILOT_LOCAL_CONNECTION -ErrorAction SilentlyContinue }
}
function Invoke-Sql([string]$Database, [string]$Sql) {
    $out = @($Sql | & (Join-Path $PostgresBin 'psql.exe') -X -A -t -q -w -v ON_ERROR_STOP=1 -h 127.0.0.1 -p $port -U $user -d $Database -f -)
    if ($LASTEXITCODE -ne 0) { throw "a query on $Database failed" }
    return @($out | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() })
}
function Get-FreePort {
    do {
        $listener = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Loopback), 0
        $listener.Start(); $number = $listener.LocalEndpoint.Port; $listener.Stop()
    } while ($number -eq 5432 -or $number -eq 5290)
    return $number
}
# Positive evidence that the server on $port is the cluster this run created. Throws otherwise.
function Assert-Cluster([string]$ExpectedIdentifier = $systemIdentifier) {
    if ($port -eq 5432) { throw 'SAFETY: port 5432' }
    if ((Get-Content -LiteralPath (Join-Path $root 'owner.marker') -TotalCount 1) -ne $id) { throw 'SAFETY: the rehearsal root is not the one this run created' }
    $row = [string](@(Invoke-Sql 'postgres' "select current_setting('cluster_name') || '|' || current_setting('data_directory') || '|' || current_setting('port') || '|' || current_setting('listen_addresses') || '|' || (select system_identifier::text from pg_control_system());")[0])
    $f = $row.Split('|')
    if ($f.Count -ne 5 -or $f[0] -ne $clusterName -or [IO.Path]::GetFullPath($f[1]) -ne $data -or $f[2] -ne "$port" -or $f[3] -ne '127.0.0.1' -or $f[4] -ne $ExpectedIdentifier) {
        throw 'SAFETY: the server that answers is not the cluster created by this run'
    }
}
function New-Database([string]$Name) {
    Assert-Cluster
    & (Join-Path $PostgresBin 'createdb.exe') -w -h 127.0.0.1 -p $port -U $user -T template0 -E UTF8 $Name
    if ($LASTEXITCODE -ne 0) { throw "createdb $Name failed" }
}
function Get-Schema([string]$Database) {
    $out = @(& (Join-Path $PostgresBin 'pg_dump.exe') -w --schema-only --no-owner --no-privileges -h 127.0.0.1 -p $port -U $user -d $Database)
    if ($LASTEXITCODE -ne 0) { throw "pg_dump --schema-only of $Database failed" }
    return (@($out | Where-Object { $_ -and $_ -notmatch '^(--|\\(un)?restrict)' }) -join "`n")
}

# Forwards a second loopback port to the rehearsal server, to show that a redirected port is noticed.
function Start-Forwarder([int]$To) {
    $listener = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Loopback), 0
    $listener.Start()
    $shell = [PowerShell]::Create()
    [void]$shell.AddScript({
        param($Listener, $To)
        while ($true) {
            try { $client = $Listener.AcceptTcpClient() } catch { break }
            $server = New-Object Net.Sockets.TcpClient; $server.Connect('127.0.0.1', $To)
            [void]$client.GetStream().CopyToAsync($server.GetStream()); [void]$server.GetStream().CopyToAsync($client.GetStream())
        }
    }).AddArgument($listener).AddArgument($To)
    [void]$shell.BeginInvoke()
    return [pscustomobject]@{ Port = $listener.LocalEndpoint.Port; Listener = $listener; Shell = $shell }
}
function Stop-Forwarder($Forwarder) { $Forwarder.Listener.Stop(); Start-Sleep -Milliseconds 300; $Forwarder.Shell.Dispose() }
# One line per table of a database: name, row count and content digest.
function Get-Fingerprint([string]$Database) {
    $tables = @(Invoke-Sql $Database "select quote_ident(schemaname) || '.' || quote_ident(tablename) from pg_tables where schemaname not in ('pg_catalog', 'information_schema') order by 1;")
    return (@($tables | ForEach-Object { "$_ " + @(Invoke-Sql $Database "select count(*) || '|' || coalesce(md5(string_agg(x::text, '' order by x::text)), '-') from $_ x;")[0] }) -join ';')
}
function Test-DatabaseExists([string]$Name) { return @(Invoke-Sql 'postgres' "select datname from pg_database where datname = '$Name';").Count -gt 0 }

try {
    # ---- 0. preflight ------------------------------------------------------------------------------------------------
    foreach ($name in @(Get-ChildItem Env: | Where-Object { $_.Name -match '^(PG|ConnectionStrings__|MIXPILOT_)' } | ForEach-Object { $_.Name })) { Remove-Item "Env:$name" }
    foreach ($tool in @('initdb', 'pg_ctl', 'pg_controldata', 'psql', 'createdb', 'dropdb', 'pg_dump', 'pg_restore', 'pg_isready')) {
        if (-not (Test-Path -LiteralPath (Join-Path $PostgresBin "$tool.exe") -PathType Leaf)) { throw "PostgreSQL tool not found: $tool (set -PostgresBin)" }
    }
    foreach ($path in @($startScript, $backupScript, $restoreScript, $importScript)) { if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "missing script: $path" } }
    if (Test-Path -LiteralPath $stateFile) { throw "SAFETY: $stateFile exists; run Start-Local.ps1 -Stop in this checkout first (the drill never stops an API it did not start)" }
    $d = New-Object IO.DirectoryInfo $root
    while ($null -ne $d) { if (Test-Path -LiteralPath (Join-Path $d.FullName '.git')) { throw 'SAFETY: the rehearsal root lies inside a Git repository' }; $d = $d.Parent }
    if (Test-Path -LiteralPath $root) { throw 'SAFETY: the rehearsal root already exists' }
    New-Item -ItemType Directory -Path $root | Out-Null
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    & icacls.exe $root /inheritance:r /grant:r "*${sid}:(OI)(CI)F" /grant:r '*S-1-5-18:(OI)(CI)F' /grant:r '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'SAFETY: the rehearsal root could not be restricted' }
    [IO.File]::WriteAllText((Join-Path $root 'owner.marker'), "$id`n")
    $env:PGPASSFILE = Join-Path $root 'pgpass'          # so that libpq never reads the user's own pgpass.conf
    [IO.File]::WriteAllText($env:PGPASSFILE, '')
    $env:MSBUILDDISABLENODEREUSE = '1'; $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'; $env:UseSharedCompilation = 'false'

    # ---- 1. the cluster ----------------------------------------------------------------------------------------------
    $password = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
    $pwFile = Join-Path $root 'pwfile'
    [IO.File]::WriteAllText($pwFile, $password)
    & (Join-Path $PostgresBin 'initdb.exe') -D $data -U $user --encoding=UTF8 --locale=C --auth-host=scram-sha-256 --auth-local=scram-sha-256 "--pwfile=$pwFile" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'initdb failed' }
    Remove-Item -LiteralPath $pwFile
    $port = Get-FreePort
    [IO.File]::AppendAllText((Join-Path $data 'postgresql.conf'), "`nlisten_addresses = '127.0.0.1'`nport = $port`ncluster_name = '$clusterName'`n")
    $line = @(& (Join-Path $PostgresBin 'pg_controldata.exe') -D $data) | Where-Object { $_ -match '^Database system identifier:' }
    $systemIdentifier = ([string]$line -split ':')[1].Trim()
    # not piped: the server inherits the output handles
    & (Join-Path $PostgresBin 'pg_ctl.exe') -D $data -l (Join-Path $root 'postgres.log') -w start
    if ($LASTEXITCODE -ne 0) { throw 'the rehearsal server did not start (see postgres.log)' }
    $serverStarted = $true
    $env:PGPASSWORD = $password
    Assert-Cluster
    Note "cluster: name=$clusterName port=$port system_identifier=$systemIdentifier data=$data"
    Check 'identity: cluster name, data directory, port, listen address and system identifier match' $true
    $rejected = $false; try { Assert-Cluster '1' } catch { $rejected = $_.Exception.Message -match '^SAFETY' }
    Check 'identity: an unexpected system identifier is rejected' $rejected
    $listeners = @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object { $_.Port -eq $port })
    Check 'identity: the server listens on loopback only' ($listeners.Count -eq 1 -and $listeners[0].Address.ToString() -eq '127.0.0.1')

    # ---- 2. start refusals (before anything is created) --------------------------------------------------------------
    Expect 'start: missing connection refused' (Invoke-Start $null) 1 'set MIXPILOT_LOCAL_CONNECTION'
    Expect 'start: malformed connection refused' (Invoke-Start 'garbage') 1 'malformed'
    Expect 'start: unsupported key refused' (Invoke-Start "Server=127.0.0.1;Port=$port") 1 'not supported'
    Expect 'start: repeated key refused' (Invoke-Start "$(Get-Connection $source);Host=127.0.0.1") 1 'repeats the key'
    Expect 'start: quoted value refused' (Invoke-Start "Host=10.255.255.1;Password=""x;Host=127.0.0.1""") 1 'quotes'
    Expect 'start: non-loopback host refused' (Invoke-Start "Host=10.255.255.1;Port=$port;Database=$source;Username=$user;Password=x") 1 'exactly 127\.0\.0\.1'
    Expect 'start: the name localhost refused' (Invoke-Start "Host=localhost;Port=$port;Database=$source;Username=$user;Password=x") 1 'exactly 127\.0\.0\.1'
    Expect 'start: missing password refused' (Invoke-Start "Host=127.0.0.1;Port=$port;Database=$source;Username=$user") 1 'password is missing'
    Expect 'start: database name carrying a connection string refused' (Invoke-Start "Host=127.0.0.1;Port=$port;Database=host=elsewhere;Username=$user;Password=x") 1 'letters, digits'
    Expect 'start: non-loopback API address refused' (Invoke-Start (Get-Connection $source) @('-ApiUrl', 'http://0.0.0.0:5999')) 1 '-ApiUrl must be'
    Expect 'start: without connection or identifier the connection is asked for first' (Invoke-Script $startScript @('-PostgresBin', $PostgresBin) -NoIdentifier) 1 'set MIXPILOT_LOCAL_CONNECTION'
    $env:MIXPILOT_LOCAL_CONNECTION = Get-Connection $source
    Expect 'identity: start requires the cluster identifier' (Invoke-Script $startScript @('-PostgresBin', $PostgresBin) -NoIdentifier) 1 'ExpectedSystemIdentifier is required'
    Remove-Item Env:MIXPILOT_LOCAL_CONNECTION
    Expect 'identity: backup requires the cluster identifier' (Invoke-Script $backupScript @('-Database', $source, '-Port', "$port", '-User', $user, '-BackupFolder', (Join-Path $root 'noid')) -NoIdentifier) 1 'ExpectedSystemIdentifier is required'
    Expect 'identity: restore requires the cluster identifier' (Invoke-Script $restoreScript @('-BackupFile', 'none', '-TargetDatabase', "drill_noid_$id", '-Port', "$port", '-User', $user) -NoIdentifier) 1 'ExpectedSystemIdentifier is required'
    Expect 'start: nothing listening refused' (Invoke-Start "Host=127.0.0.1;Port=$(Get-FreePort);Database=$source;Username=$user;Password=x") 1 'does not answer'
    Expect 'start: wrong password refused' (Invoke-Start "Host=127.0.0.1;Port=$port;Database=postgres;Username=$user;Password=wrong") 1 'rejects the credentials'
    Expect 'start: nonexistent database refused (never created)' (Invoke-Start (Get-Connection $source)) 1 'never creates a database'
    Check 'start: the refused database was not created' (@(Invoke-Sql 'postgres' "select datname from pg_database where datname = '$source';").Count -eq 0)

    $mock = Join-Path $root 'mock\scripts'
    New-Item -ItemType Directory -Path $mock -Force | Out-Null
    Copy-Item -LiteralPath $startScript -Destination $mock
    [IO.File]::WriteAllText((Join-Path $mock 'Test-RuntimeGate.ps1'), "Write-Output 'RESULT FAIL (mocked)'`nexit 1`n")
    Expect 'start: a failing runtime gate (mocked gate) stops the start' (Invoke-Start (Get-Connection $source) @() (Join-Path $mock 'Start-Local.ps1')) 1 'runtime security gate failed'

    # ---- 3. migrations -----------------------------------------------------------------------------------------------
    New-Database $source
    Expect 'migrate: pending migrations without -ApplyMigrations refused' (Invoke-Start (Get-Connection $source) @('-NoStart')) 1 '6 migration\(s\) are pending'
    Assert-Cluster
    Expect 'migrate: six migrations applied to the empty database' (Invoke-Start (Get-Connection $source) @('-ApplyMigrations', '-NoStart')) 0 'migrations: 6 applied, in order'
    $history = @(Invoke-Sql $source 'select "MigrationId" from public."__EFMigrationsHistory" order by "MigrationId";')
    $names = @($history | ForEach-Object { $_ -replace '^\d+_', '' }) -join ','
    Check 'migrate: names and order' ($names -eq 'InitialMixPilot,SetApproval,IdempotencyRecords,SetGenerationJobs,TrackMetadata,EnergyProfiles') ($history -join ' ')
    Expect 'migrate: second run is idempotent' (Invoke-Start (Get-Connection $source) @('-ApplyMigrations', '-NoStart')) 0 'migrations: 6 applied, in order'
    Push-Location $repository
    try {
        $env:ConnectionStrings__MixPilot = Get-Connection $source
        $model = @(& dotnet ef migrations has-pending-model-changes --project src/MixPilot.Infrastructure --startup-project src/MixPilot.Api)
        Check 'migrate: the model has no changes beyond the migrations' ($LASTEXITCODE -eq 0) ([string]($model | Select-Object -Last 1))
    }
    finally { Pop-Location; Remove-Item Env:ConnectionStrings__MixPilot -ErrorAction SilentlyContinue }

    $unknownDb = "drill_unknown_$id"; New-Database $unknownDb
    Expect 'migrate: prepare a database for history tampering' (Invoke-Start (Get-Connection $unknownDb) @('-ApplyMigrations', '-NoStart')) 0 'migrations: 6 applied'
    Assert-Cluster
    Invoke-Sql $unknownDb 'insert into public."__EFMigrationsHistory" values (''99999999999999_Unknown'', ''10.0.15'');' | Out-Null
    Expect 'migrate: unknown migration refused' (Invoke-Start (Get-Connection $unknownDb) @('-ApplyMigrations', '-NoStart')) 1 'does not know'
    Invoke-Sql $unknownDb 'delete from public."__EFMigrationsHistory" where "MigrationId" like ''9999%'' or "MigrationId" like ''%InitialMixPilot'';' | Out-Null
    Expect 'migrate: history that is not a prefix refused' (Invoke-Start (Get-Connection $unknownDb) @('-ApplyMigrations', '-NoStart')) 1 'not a prefix'

    $tableName = [string](@(Invoke-Sql $source "select quote_ident(tablename) from pg_tables where schemaname = 'public' and tablename = 'Tracks';")[0])
    Expect 'target: an unexpected cluster system identifier is refused' (Invoke-Start (Get-Connection $source) @('-NoStart', '-ExpectedSystemIdentifier', '1')) 1 'does not have the expected system identifier'
    Expect 'target: the expected system identifier is accepted' (Invoke-Start (Get-Connection $source) @('-NoStart', '-ExpectedSystemIdentifier', $systemIdentifier)) 0 'target verified'
    $forward = Start-Forwarder $port
    try {
        $redirected = "Host=127.0.0.1;Port=$($forward.Port);Database=$source;Username=$user;Password=$password"
        Expect 'target: a forwarded port is refused by start' (Invoke-Start $redirected @('-NoStart')) 1 'is not the named target'
    }
    finally { Stop-Forwarder $forward }

    $foreignDb = "drill_foreign_$id"; New-Database $foreignDb
    Invoke-Sql $foreignDb "create table public.someone_elses (x int); insert into public.someone_elses values (7);" | Out-Null
    Expect 'migrate: a non-empty database without migration history is refused' (Invoke-Start (Get-Connection $foreignDb) @('-ApplyMigrations', '-NoStart')) 1 'belongs to something else'
    Check 'migrate: the foreign database was not changed' (@(Invoke-Sql $foreignDb "select count(*) from pg_tables where schemaname = 'public';")[0] -eq '1' -and @(Invoke-Sql $foreignDb 'select x from public.someone_elses;')[0] -eq '7')

    $weak = "drill_weak_$id"; $weakDb = "drill_weakdb_$id"
    $weakPassword = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
    Assert-Cluster
    Invoke-Sql 'postgres' "create role $weak login password '$weakPassword';" | Out-Null
    New-Database $weakDb
    Expect 'migrate: a failing migration (no CREATE right) is reported and nonzero' (Invoke-Start "Host=127.0.0.1;Port=$port;Database=$weakDb;Username=$weak;Password=$weakPassword" @('-ApplyMigrations', '-NoStart')) 1 'permission denied[\s\S]*applying the migrations to .* failed'

    # ---- 4. the API and synthetic data -------------------------------------------------------------------------------
    $apiPort = Get-FreePort; $apiUrl = "http://127.0.0.1:$apiPort"
    $busy = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Loopback), $apiPort
    $busy.Start()
    try { Expect 'start: an occupied API port refused' (Invoke-Start (Get-Connection $source) @('-ApiUrl', $apiUrl)) 1 'already listens' }
    finally { $busy.Stop() }
    Assert-Cluster
    $apiStarted = $true
    $decoy = "Host=127.0.0.1;Port=$(Get-FreePort);Database=decoy;Username=decoy;Password=decoy"
    $env:ConnectionStrings__MixPilot = $decoy; $env:CUSTOMCONNSTR_MixPilot = $decoy; $env:PGHOSTADDR = '10.255.255.1'; $env:PGPORT = "$(Get-FreePort)"
    Expect 'api: starts and is ready on the migrated database' (Invoke-Start (Get-Connection $source) @('-ApiUrl', $apiUrl)) 0 'START OK: the API answers /health/ready'
    Remove-Item Env:ConnectionStrings__MixPilot, Env:CUSTOMCONNSTR_MixPilot, Env:PGHOSTADDR, Env:PGPORT -ErrorAction SilentlyContinue
    $application = (Get-Content -LiteralPath $stateFile -TotalCount 1).Split('|')[4].Trim()
    Check 'api: its uniquely named connections are on the rehearsal database, despite decoy connection settings' ([int](@(Invoke-Sql 'postgres' "select count(*) from pg_stat_activity where datname = '$source' and application_name = '$application';")[0]) -gt 0)
    $first = (Get-Content -LiteralPath $stateFile -TotalCount 1).Split('|')[0]
    Expect 'api: a second run is idempotent' (Invoke-Start (Get-Connection $source) @('-ApiUrl', $apiUrl)) 0 'START OK'
    Check 'api: the second run started no other process' ((Get-Content -LiteralPath $stateFile -TotalCount 1).Split('|')[0] -eq $first)
    Expect 'api: a second run with another API address refused' (Invoke-Start (Get-Connection $source) @('-ApiUrl', "http://127.0.0.1:$(Get-FreePort)")) 1 'uses another database or address'
    $import = Invoke-Script $importScript @('-BaseUrl', $apiUrl)
    Check 'data: the synthetic sample library was imported through the API' ($import.Exit -eq 0) "exit $($import.Exit)"
    $rowsInCsv = @(Import-Csv -LiteralPath (Join-Path $repository 'samples\library.csv')).Count
    $synthetic = "select count(*) from public.$tableName x where x::text like '%Synthetic Track%';"
    $imported = [int](@(Invoke-Sql $source $synthetic)[0])
    Check 'data: every sample row is in the database' ($imported -eq $rowsInCsv) "$imported of $rowsInCsv in $tableName"
    Expect 'api: -Stop ends it' (Invoke-Start $null @('-Stop')) 0 'STOP: ended'
    Start-Sleep -Seconds 2
    Check 'api: the port is free after -Stop' (@([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object { $_.Port -eq $apiPort }).Count -eq 0)

    # ---- 5. backup ---------------------------------------------------------------------------------------------------
    $backups = Join-Path $root 'backups'
    $common = @('-Port', "$port", '-User', $user, '-PostgresBin', $PostgresBin)
    Assert-Cluster
    Expect 'backup: succeeds' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', $backups) + $common)) 0 'BACKUP OK'
    $dump = @(Get-ChildItem -LiteralPath $backups -Filter '*.dump' -File)[0].FullName
    $manifest = Get-Content -LiteralPath "$dump.tables.json" -Raw | ConvertFrom-Json
    Check 'backup: SHA-256 file and manifest match the dump' ($manifest.sha256 -eq (Get-FileHash -LiteralPath $dump).Hash.ToLowerInvariant() -and (Get-Content -LiteralPath "$dump.sha256" -TotalCount 1).StartsWith($manifest.sha256))
    Check 'backup: the manifest records the six migrations in order' ((@($manifest.migrations) -join '|') -eq ($history -join '|'))
    $allowed = @($sid, 'S-1-5-18', 'S-1-5-32-544')
    $sidType = [Security.Principal.SecurityIdentifier]
    $acl = Get-Acl -LiteralPath $backups
    $rules = @($acl.GetAccessRules($true, $true, $sidType)) + @((Get-Acl -LiteralPath $dump).GetAccessRules($true, $true, $sidType))
    Check 'backup: the new folder and the dump allow only the user, SYSTEM and Administrators' ($acl.AreAccessRulesProtected -and @($rules | Where-Object { $allowed -notcontains $_.IdentityReference.Value }).Count -eq 0)
    Expect 'backup: a second backup succeeds' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', $backups) + $common)) 0 'BACKUP OK'
    Check 'backup: the earlier backup was not deleted' (@(Get-ChildItem -LiteralPath $backups -Filter '*.dump' -File).Count -eq 2 -and (Test-Path -LiteralPath $dump))

    $fakeRepo = Join-Path $root 'fakerepo'; New-Item -ItemType Directory -Path (Join-Path $fakeRepo '.git') -Force | Out-Null
    Expect 'backup: folder inside a Git repository refused' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', (Join-Path $fakeRepo 'b')) + $common)) 1 'inside a Git repository'
    Expect 'backup: folder inside the data directory refused' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', (Join-Path $data 'b')) + $common)) 1 'inside the PostgreSQL data directory'
    $open = Join-Path $root 'open'; New-Item -ItemType Directory -Path $open | Out-Null
    & icacls.exe $open /grant '*S-1-1-0:(OI)(CI)R' | Out-Null
    Expect 'backup: folder readable by Everyone refused' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', $open) + $common)) 1 'not private'
    $bkTarget = Join-Path $root 'plain'; New-Item -ItemType Directory -Path $bkTarget | Out-Null
    $junction = Join-Path $root 'junction'; New-Item -ItemType Junction -Path $junction -Target $bkTarget | Out-Null
    Expect 'backup: folder behind a junction refused' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', (Join-Path $junction 'b')) + $common)) 1 'junction or symbolic link'
    [IO.Directory]::Delete($junction)
    Expect 'backup: database name carrying a connection string refused' (Invoke-Script $backupScript (@('-Database', 'x host=elsewhere', '-BackupFolder', $backups) + $common)) 1 'letters, digits'
    Expect 'backup: user name carrying a connection string refused' (Invoke-Script $backupScript @('-Database', $source, '-BackupFolder', $backups, '-Port', "$port", '-User', 'a b=c')) 1 'letters, digits'
    Expect 'backup: network path refused' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', '\\127.0.0.1\nosuchshare\b') + $common)) 1 'network or device path'
    $letter = @([char[]](81..90) | Where-Object { -not (Test-Path -LiteralPath "$($_):\") })[0]
    & subst.exe "$($letter):" $bkTarget
    try { Expect 'backup: substituted drive refused' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', "$($letter):\b") + $common)) 1 'substituted drive' }
    finally { & subst.exe "$($letter):" /d }
    Expect 'backup: an unexpected cluster system identifier is refused' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', $backups, '-ExpectedSystemIdentifier', '1') + $common)) 1 'does not have the expected system identifier'
    $forward = Start-Forwarder $port
    try { Expect 'target: a forwarded port is refused by backup' (Invoke-Script $backupScript @('-Database', $source, '-BackupFolder', $backups, '-Port', "$($forward.Port)", '-User', $user, '-PostgresBin', $PostgresBin)) 1 'is not the named target' }
    finally { Stop-Forwarder $forward }
    $env:PGPASSWORD = $null; $passFile = $env:PGPASSFILE; $env:PGPASSFILE = $null
    Expect 'backup: missing password refused' (Invoke-Script $backupScript (@('-Database', $source, '-BackupFolder', $backups) + $common)) 1 'set PGPASSWORD'
    $env:PGPASSWORD = $password; $env:PGPASSFILE = $passFile
    Check 'backup: the refusals wrote no further backup' (@(Get-ChildItem -LiteralPath $backups -Filter '*.dump' -File).Count -eq 2)

    # ---- 6. restore ----------------------------------------------------------------------------------------------------
    $sourceBefore = Get-Fingerprint $source
    $dumpBefore = (Get-FileHash -LiteralPath $dump).Hash
    Assert-Cluster
    Expect 'restore: into a different database, every table digest equal' (Invoke-Script $restoreScript (@('-BackupFile', $dump, '-TargetDatabase', $target) + $common)) 0 'RESTORE OK'
    Check 'restore: schema equals the source' ((Get-Schema $source) -eq (Get-Schema $target))
    $query = "select md5(string_agg(x::text, '|' order by x::text)) || ' ' || count(*) from public.$tableName x;"
    Check 'restore: synthetic track rows equal the source' (@(Invoke-Sql $source $query)[0] -eq @(Invoke-Sql $target $query)[0] -and [int](@(Invoke-Sql $target $synthetic)[0]) -eq $rowsInCsv) ([string]@(Invoke-Sql $target $query)[0])
    $targetBefore = Get-Fingerprint $target
    Expect 'restore: existing nonempty destination refused' (Invoke-Script $restoreScript (@('-BackupFile', $dump, '-TargetDatabase', $target) + $common)) 1 'only creates new databases'
    Check 'restore: the refused destination is unchanged' ((Get-Fingerprint $target) -eq $targetBefore)
    $emptyDb = "drill_empty_$id"; New-Database $emptyDb
    Expect 'restore: existing empty destination refused' (Invoke-Script $restoreScript (@('-BackupFile', $dump, '-TargetDatabase', $emptyDb) + $common)) 1 'only creates new databases'
    Expect 'restore: the source database as destination refused' (Invoke-Script $restoreScript (@('-BackupFile', $dump, '-TargetDatabase', $source) + $common)) 1 'only creates new databases'
    Expect 'restore: an unexpected cluster system identifier is refused' (Invoke-Script $restoreScript (@('-BackupFile', $dump, '-TargetDatabase', "drill_wrongid_$id", '-ExpectedSystemIdentifier', '1') + $common)) 1 'does not have the expected system identifier'
    $forward = Start-Forwarder $port
    try { Expect 'target: a forwarded port is refused by restore' (Invoke-Script $restoreScript @('-BackupFile', $dump, '-TargetDatabase', "drill_wrongid_$id", '-Port', "$($forward.Port)", '-User', $user, '-PostgresBin', $PostgresBin)) 1 'is not the named target' }
    finally { Stop-Forwarder $forward }
    Check 'restore: the target refusals created no database' (-not (Test-DatabaseExists "drill_wrongid_$id"))

    $bad = Join-Path $root 'bad'; New-Item -ItemType Directory -Path $bad | Out-Null
    function Copy-Set([string]$Name) {
        $folder = Join-Path $bad $Name
        New-Item -ItemType Directory -Path $folder | Out-Null
        foreach ($suffix in @('', '.sha256', '.tables.json')) { Copy-Item -LiteralPath "$dump$suffix" -Destination $folder }
        return (Join-Path $folder ([IO.Path]::GetFileName($dump)))
    }
    function Restore-Bad([string]$File, [string]$Database = "drill_bad_$id") { Invoke-Script $restoreScript (@('-BackupFile', $File, '-TargetDatabase', $Database) + $common) }
    function Edit-Manifest([string]$File, [scriptblock]$Change) {
        $m = Get-Content -LiteralPath "$File.tables.json" -Raw | ConvertFrom-Json
        & $Change $m
        [IO.File]::WriteAllText("$File.tables.json", ($m | ConvertTo-Json -Depth 5))
    }
    Expect 'restore: missing backup file refused' (Restore-Bad (Join-Path $bad 'none.dump')) 1 'incomplete, missing'
    $f = Copy-Set 'nomanifest'; Remove-Item -LiteralPath "$f.tables.json"
    Expect 'restore: incomplete backup set refused' (Restore-Bad $f) 1 'incomplete, missing'
    $f = Copy-Set 'changed'; [IO.File]::AppendAllText($f, 'x')
    Expect 'restore: changed dump refused' (Restore-Bad $f) 1 'does not match its recorded SHA-256'
    $f = Copy-Set 'foreign'; Edit-Manifest $f { param($m) $m.sha256 = '0' * 64 }
    Expect 'restore: manifest of another dump refused' (Restore-Bad $f) 1 'does not belong'
    $f = Copy-Set 'injected'; Edit-Manifest $f { param($m) $m.tables | Add-Member -NotePropertyName 'public.x x; drop table y; --' -NotePropertyValue ('0|-') }
    Expect 'restore: unexpected table name in the manifest refused' (Restore-Bad $f) 1 'not a plain identifier'
    $f = Copy-Set 'digestform'; Edit-Manifest $f { param($m) @($m.tables.PSObject.Properties)[0].Value = 'junk' }
    Expect 'restore: malformed table digest refused' (Restore-Bad $f) 1 'malformed digest'
    $f = Copy-Set 'format'; Edit-Manifest $f { param($m) $m.format = 1 }
    Expect 'restore: other manifest format refused' (Restore-Bad $f) 1 'manifest format'
    $f = Copy-Set 'filename'; Edit-Manifest $f { param($m) $m.dumpFile = 'other.dump' }
    Expect 'restore: manifest naming another file refused' (Restore-Bad $f) 1 'names another dump file'
    $f = Copy-Set 'sourcename'; Edit-Manifest $f { param($m) $m.sourceDatabase = 'x y' }
    Expect 'restore: invalid source database name refused' (Restore-Bad $f) 1 'no valid source database'
    $f = Copy-Set 'migname'; Edit-Manifest $f { param($m) $m.migrations = @('junk') }
    Expect 'restore: malformed migration name refused' (Restore-Bad $f) 1 'malformed migration name'
    $f = Copy-Set 'miglist'; Edit-Manifest $f { param($m) $m.migrations = @($m.migrations | Select-Object -First 5) }
    Expect 'restore: migration list inconsistent with the restored history fails' (Restore-Bad $f "drill_miglist_$id") 1 'migration history'
    Check 'restore: the refusals created no database' (@(Invoke-Sql 'postgres' "select datname from pg_database where datname = 'drill_bad_$id';").Count -eq 0)
    $f = Copy-Set 'digestvalue'; Edit-Manifest $f { param($m) @($m.tables.PSObject.Properties)[0].Value = '12345|' + ('a' * 32) }
    Expect 'restore: wrong table digest fails verification' (Restore-Bad $f "drill_mismatch_$id") 1 'restored data differs'
    $f = Copy-Set 'corrupt'
    $bytes = [IO.File]::ReadAllBytes($f); [IO.File]::WriteAllBytes($f, $bytes[0..([int]($bytes.Length / 2))])
    $hash = (Get-FileHash -LiteralPath $f).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$f.sha256", "$hash *$([IO.Path]::GetFileName($f))`n"); Edit-Manifest $f { param($m) $m.sha256 = $hash }
    Expect 'restore: a truncated dump with matching hashes fails and is left for inspection' (Restore-Bad $f "drill_corrupt_$id") 1 'pg_restore stopped'
    $f = Copy-Set 'srcname'; Edit-Manifest $f { param($m) $m.sourceDatabase = "drill_named_$id" }
    Expect 'restore: target named like the source refused' (Restore-Bad $f "drill_named_$id") 1 'name of the source database'
    Expect 'restore: system database target refused' (Restore-Bad $dump 'postgres') 1 'system database'
    Expect 'restore: target name carrying a connection string refused' (Restore-Bad $dump 'x host=elsewhere') 1 'only letters, digits'
    $f = Copy-Set 'unreadable'
    $me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    & icacls.exe $f /deny "${me}:(R)" | Out-Null
    try { $r = Restore-Bad $f; Check 'restore: unreadable backup file fails' ($r.Exit -ne 0 -and $r.Text -notmatch 'RESTORE OK') "exit $($r.Exit): $($r.Last)" }
    finally { & icacls.exe $f /remove:d $me | Out-Null }

    Check 'restore: the source database is unchanged after every restore attempt' ((Get-Fingerprint $source) -eq $sourceBefore)
    Check 'restore: the original backup is unchanged after every restore attempt' ((Get-FileHash -LiteralPath $dump).Hash -eq $dumpBefore)

    # ---- 7. the API on the restored database ---------------------------------------------------------------------------
    Assert-Cluster
    $apiPort = Get-FreePort; $apiUrl = "http://127.0.0.1:$apiPort"
    Expect 'recovery: the API starts on the restored database' (Invoke-Start (Get-Connection $target) @('-ApiUrl', $apiUrl)) 0 'START OK: the API answers /health/ready'
    Check 'recovery: its connections are on the restored database' ([int](@(Invoke-Sql 'postgres' "select count(*) from pg_stat_activity where datname = '$target' and pid <> pg_backend_pid();")[0]) -gt 0)
    Expect 'recovery: -Stop ends it' (Invoke-Start $null @('-Stop')) 0 'STOP: ended'

    # ---- 7b. an ordinary (not superuser) database user, as an installed PostgreSQL would normally have ------------------
    $appUser = "drill_app_$id"; $appDb = "drill_appdb_$id"; $appRestored = "drill_appdst_$id"
    $appPassword = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
    Assert-Cluster
    Invoke-Sql 'postgres' "create role $appUser login createdb password '$appPassword';" | Out-Null
    Invoke-Sql 'postgres' "create database $appDb owner $appUser template template0 encoding 'UTF8';" | Out-Null
    $appConnection = "Host=127.0.0.1;Port=$port;Database=$appDb;Username=$appUser;Password=$appPassword"
    Expect 'ordinary user: migrations apply' (Invoke-Start $appConnection @('-ApplyMigrations', '-NoStart')) 0 'migrations: 6 applied'
    $env:PGPASSWORD = $appPassword
    try {
        $appBackups = Join-Path $root 'app-backups'
        $appCommon = @('-Database', $appDb, '-BackupFolder', $appBackups, '-Port', "$port", '-User', $appUser, '-PostgresBin', $PostgresBin)
        Expect 'ordinary user: backup without -PostgresDataDirectory refused' (Invoke-Script $backupScript $appCommon) 1 'pass -PostgresDataDirectory'
        $result = Invoke-Script $backupScript ($appCommon + @('-PostgresDataDirectory', $data))
        Expect 'ordinary user: backup with -PostgresDataDirectory succeeds' $result 0 'BACKUP OK'
        $appDump = @(Get-ChildItem -LiteralPath $appBackups -Filter '*.dump' -File)[0].FullName
        Expect 'ordinary user: restore into a new database is verified' (Invoke-Script $restoreScript @('-BackupFile', $appDump, '-TargetDatabase', $appRestored, '-Port', "$port", '-User', $appUser, '-PostgresBin', $PostgresBin)) 0 'RESTORE OK'
        Check 'ordinary user: no output held the password' (-not (($report -join "`n").Contains($appPassword)))
    }
    finally { $env:PGPASSWORD = $password }

    # ---- 8. parameter binding (stubs: each script's real parameter block and no body; nothing can be contacted) --------
    $stubs = Join-Path $root 'stubs'; New-Item -ItemType Directory -Path $stubs | Out-Null
    $required = @{ 'Start-Local' = @(); 'Backup-Database' = @('-Database', 'stub', '-Port', '2000', '-User', 'stub'); 'Restore-Database' = @('-BackupFile', 'stub', '-TargetDatabase', 'stub', '-Port', '2000', '-User', 'stub') }
    foreach ($path in @($startScript, $backupScript, $restoreScript)) {
        $name = [IO.Path]::GetFileNameWithoutExtension($path)
        $tokens = $null; $errors = $null
        $ast = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
        $stub = Join-Path $stubs "$name.ps1"
        [IO.File]::WriteAllText($stub, ((@($ast.ParamBlock.Attributes | ForEach-Object { $_.Extent.Text }) + $ast.ParamBlock.Extent.Text + "'BOUND'") -join "`n"))
        function Invoke-Stub([string[]]$Extra) { $all = @($required[$name]) + $Extra; return ((& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "`$ErrorActionPreference='Continue'; try { & '$stub' $($all -join ' ') } catch { `$_.FullyQualifiedErrorId }" 2>&1) -join ' ') }
        Check "parameters (stub): $name binds its ordinary arguments" ((Invoke-Stub @()) -match 'BOUND')
        $extras = @('-Confirm', '-C', '-Confirm:$false', '-ConfirmRealDatabase', '-AllowRealTarget x', '-Replace', '-ReplaceExisting', '-Force', '-WhatIf', 'strayvalue')
        if ($name -ne 'Start-Local') { $extras += '-DatabaseHost x' }
        foreach ($extra in $extras) {
            $out = Invoke-Stub @($extra)
            Check "parameters (stub): $name rejects $extra" ($out -notmatch 'BOUND' -and $out -match 'ParameterNotFound')
        }
    }

    # ---- 9. guards for values this drill must never use, with the script's own guard statement and a mocked refusal ----
    foreach ($path in @($startScript, $backupScript, $restoreScript)) {
        $name = [IO.Path]::GetFileNameWithoutExtension($path)
        $tokens = $null; $errors = $null
        $ast = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
        $guard = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.IfStatementAst] -and $n.Clauses[0].Item1.Extent.Text -match '-eq 5432' }, $true))
        Check "static: $name has exactly one guard for port 5432 and database mixpilot" ($guard.Count -eq 1)
        $body = @"
function Stop-Local(`$m) { 'REFUSED' }
function Stop-Backup(`$m) { 'REFUSED' }
function Stop-Restore(`$m) { 'REFUSED' }
`$dbPort = `$a[0]; `$Port = `$a[0]; `$dbName = `$a[1]; `$Database = `$a[1]; `$TargetDatabase = `$a[1]
$($guard[0].Extent.Text)
"@
        $run = { param($p, $d) $a = @($p, $d); @(& ([scriptblock]::Create($body))) -contains 'REFUSED' }
        Check "mocked: $name refuses port 5432" (& $run 5432 'other')
        Check "mocked: $name refuses database mixpilot in any letter case" ((& $run 2000 'mixpilot') -and (& $run 2000 'MixPilot'))
        Check "mocked: $name lets another port and name pass the guard" (-not (& $run 2000 'other'))
        $text = Get-Content -LiteralPath $path -Raw
        $firstTool = [regex]::Match($text, '& \$(psql|pgIsReady|pgDump|pgRestore|createdb)\b')
        Check "static: $name runs the guard before any database tool" ($firstTool.Success -and $guard[0].Extent.StartOffset -lt $firstTool.Index)
        Check "static: $name has no drop command, replace switch or override switch" ($text -notmatch '(?i)dropdb|drop\s+database|ReplaceExisting|ConfirmRealDatabase|AllowRealTarget')
    }

}
catch {
    Check 'the drill ran to its end' $false $_.Exception.Message
}
finally {
    Remove-Item Env:MIXPILOT_LOCAL_CONNECTION -ErrorAction SilentlyContinue
    if ($apiStarted -and (Test-Path -LiteralPath $stateFile)) { (Invoke-Start $null @('-Stop')).Last }
    if ($serverStarted) {
        & (Join-Path $PostgresBin 'pg_ctl.exe') -D $data -m fast -w stop
        if ($LASTEXITCODE -ne 0) { Check 'cleanup: the rehearsal server stopped' $false } else { $serverStarted = $false; Check 'cleanup: the rehearsal server stopped' $true }
    }
    $marker = Join-Path $root 'owner.marker'
    if ((Test-Path -LiteralPath $marker) -and (Get-Content -LiteralPath $marker -TotalCount 1) -eq $id) {
        foreach ($file in @('pwfile', 'pgpass')) { $p = Join-Path $root $file; if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p } }
        if (-not $serverStarted -and (Test-Path -LiteralPath $data)) { Remove-Item -LiteralPath $data -Recurse -Force }
        Note "kept for inspection (delete by hand): $root"
        Note "result: $($script:passed) passed, $($script:failed) failed"
        [IO.File]::WriteAllLines((Join-Path $root 'report.txt'), $report)
    }
    Remove-Item Env:PGPASSWORD, Env:PGPASSFILE -ErrorAction SilentlyContinue
}
if ($script:failed -gt 0) { exit 1 }
exit 0
