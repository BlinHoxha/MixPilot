<#
.SYNOPSIS
  Checks the prerequisites and starts the local MixPilot API (task MP-REL-006).

.DESCRIPTION
  WARNING: port 5432 and a database named 'mixpilot' may be your existing database. The repository has no default
  connection: the API and 'dotnet ef' need an explicit ConnectionStrings__MixPilot and stop without it.

  The connection is read from the environment variable MIXPILOT_LOCAL_CONNECTION in exactly this form (these five keys
  only, no quotes, no duplicates):
      Host=127.0.0.1;Port=<port>;Database=<name>;Username=<user>;Password=<password>
  Only the literal address 127.0.0.1 is accepted: 'localhost' can resolve differently for different programs.
  There is no switch that allows port 5432 or a database named 'mixpilot': v0.1 does not support either. A different
  port or name does not prove a database is safe or yours: you choose the target, and the script checks that the server
  which answers is the one you named (database, user, port, loopback address and the cluster's system identifier).
  -ExpectedSystemIdentifier is required. Read it from the data folder of your own cluster with pg_controldata, never
  from a server you are about to trust (docs/local-setup.md).
  The password is never printed, stored or put on a command line. The script never creates a database.

  Checks, in order, each a clear failure before the next one runs:
    1. The runtime security gate (scripts/Test-RuntimeGate.ps1) passes on this machine. There is no switch to skip it.
       A patched SDK is not a patched runtime; a published artifact needs its own run of the gate with -PublishPath.
    2. The connection is well formed, names 127.0.0.1, and not port 5432 or the database 'mixpilot'.
    3. PostgreSQL answers, the database exists and accepts the credentials, and the server confirms the target.
    4. The applied migrations are a prefix of the migrations in the code, in order. Pending migrations are applied only
       with -ApplyMigrations. A database with unknown migrations is refused, and so is a database that has tables but
       no migration history (it belongs to something else).
    5. Nothing else listens on the API port. The API is started with the 'http' launch profile (Development: the
       development identity and Swagger are on) and this connection, and the script waits for /health/ready. A second
       run finds its own running API and only reports it. The API's connections must show up on the verified server
       under a name unique to this start; otherwise the API is stopped.
  -Stop ends the API this script started (and its child processes). -NoStart stops after the checks.
  The web app is started separately, from the frontend repository.

  Exit codes: 0 ready (or already running); 1 refused or failed; 2 unexpected error.

.EXAMPLE
  $env:MIXPILOT_LOCAL_CONNECTION = 'Host=127.0.0.1;Port=55442;Database=mixpilot_local;Username=mixpilot_app;Password=<password>'
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Start-Local.ps1 -ApplyMigrations -ExpectedSystemIdentifier <number>
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [string]$ApiUrl = 'http://localhost:5290',
    [string]$PostgresBin = 'C:\Program Files\PostgreSQL\17\bin',
    [ValidateRange(5, 900)][int]$WaitSeconds = 180,
    [switch]$ApplyMigrations,
    [string]$ExpectedSystemIdentifier,
    [switch]$NoStart,
    [switch]$Stop
)

$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$localFolder = Join-Path $repository '.local'
$stateFile = Join-Path $localFolder 'start-local.state'

# written straight to standard output, so that a refusal made inside a captured expression is not swallowed
function Stop-Local([string]$Message) { [Console]::Out.WriteLine("START REFUSED: $Message"); exit 1 }
function Get-Status([string]$Url) {
    try { return [int](Invoke-WebRequest -UseBasicParsing -Uri $Url -TimeoutSec 5).StatusCode }
    catch { if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode } else { return 0 } }
}
function Test-PortListening([int]$Number) {
    return @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object { $_.Port -eq $Number }).Count -gt 0
}
# The state file holds "pid|start time|target|url". A process id alone is not proof: ids are reused.
function Get-StartedApi {
    if (-not (Test-Path -LiteralPath $stateFile -PathType Leaf)) { return $null }
    $fields = ([string](Get-Content -LiteralPath $stateFile -TotalCount 1)).Split('|')
    if ($fields.Count -ne 5 -or $fields[0] -notmatch '^\d+$') { return $null }
    $process = Get-Process -Id ([int]$fields[0]) -ErrorAction SilentlyContinue
    if ($null -eq $process -or $process.StartTime.ToUniversalTime().Ticks.ToString() -ne $fields[1]) { return $null }
    return [pscustomobject]@{ Id = $process.Id; Target = $fields[2]; Url = $fields[3]; Application = $fields[4] }
}

$previousPassword = $env:PGPASSWORD
try {
    if ($Stop) {
        $running = Get-StartedApi
        if ($null -eq $running) { Write-Output 'STOP: no API started by this script is running.'; exit 0 }
        & taskkill.exe /PID $running.Id /T /F | Out-Null
        if ($LASTEXITCODE -ne 0) { Stop-Local "the API process $($running.Id) could not be ended." }
        Remove-Item -LiteralPath $stateFile
        Write-Output "STOP: ended the API process $($running.Id) and its children."; exit 0
    }

    # ---- 1. the runtime gate ------------------------------------------------------------------------------------
    $gate = Join-Path $PSScriptRoot 'Test-RuntimeGate.ps1'
    if (-not (Test-Path -LiteralPath $gate -PathType Leaf)) { Stop-Local 'scripts/Test-RuntimeGate.ps1 is missing; this checkout is incomplete.' }
    $gateOutput = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $gate
    if ($LASTEXITCODE -ne 0) {
        $gateOutput | Where-Object { $_ -match '^(FAIL|ERROR|RESULT)' } | ForEach-Object { Write-Output "  $_" }
        Stop-Local 'the runtime security gate failed on this machine (see docs/security-runtime-gate.md). Install .NET 10.0.16 or later and run again.'
    }
    Write-Output 'runtime gate: PASS (installed runtimes only; a published artifact needs its own run with -PublishPath)'

    # ---- 2. the connection ------------------------------------------------------------------------------------------
    $connection = $env:MIXPILOT_LOCAL_CONNECTION
    if ([string]::IsNullOrWhiteSpace($connection)) { Stop-Local 'set MIXPILOT_LOCAL_CONNECTION in this process; it is never printed or stored.' }
    if ($connection -match '["'']') { Stop-Local 'the connection string may not contain quotes.' }
    $parts = @{}
    foreach ($pair in $connection.Split(';')) {
        if ([string]::IsNullOrWhiteSpace($pair)) { continue }
        $i = $pair.IndexOf('=')
        if ($i -lt 1) { Stop-Local 'the connection string is malformed (expected key=value pairs).' }
        $key = $pair.Substring(0, $i).Trim().ToLowerInvariant()
        if (@('host', 'port', 'database', 'username', 'password') -notcontains $key) { Stop-Local "the connection string key '$key' is not supported (use Host, Port, Database, Username, Password)." }
        if ($parts.ContainsKey($key)) { Stop-Local "the connection string repeats the key '$key'; the target would be ambiguous." }
        $parts[$key] = $pair.Substring($i + 1).Trim()
    }
    foreach ($key in @('host', 'port', 'database', 'username', 'password')) { if ([string]::IsNullOrWhiteSpace($parts[$key])) { Stop-Local "the connection string needs Host, Port, Database, Username and Password ($key is missing)." } }
    $dbHost = $parts['host']; $dbName = $parts['database']; $dbUser = $parts['username']
    if ($dbHost -cne '127.0.0.1') { Stop-Local 'the connection host must be exactly 127.0.0.1.' }
    if ($parts['port'] -notmatch '^\d{1,5}$' -or [int]$parts['port'] -lt 1 -or [int]$parts['port'] -gt 65535) { Stop-Local 'the connection port is not a port number.' }
    $dbPort = [int]$parts['port']
    foreach ($identifier in @($dbName, $dbUser)) { if ($identifier -notmatch '^[A-Za-z_][A-Za-z0-9_]{0,62}$') { Stop-Local 'database and user names may contain only letters, digits and underscores.' } }
    if ($dbPort -eq 5432 -or $dbName -ieq 'mixpilot') {
        Stop-Local "port 5432 and the database name 'mixpilot' are not supported: they are the defaults of an existing installation. Nothing was contacted."
    }
    if ($ExpectedSystemIdentifier -notmatch '^\d{1,20}$') { Stop-Local '-ExpectedSystemIdentifier is required: read it with pg_controldata from your own data folder (docs/local-setup.md). Nothing was contacted.' }
    $api = $null
    if (-not [Uri]::TryCreate($ApiUrl, [UriKind]::Absolute, [ref]$api) -or $api.Scheme -ne 'http' -or @('localhost', '127.0.0.1') -notcontains $api.Host) { Stop-Local '-ApiUrl must be an http address on localhost or 127.0.0.1.' }
    $target = "${dbHost}:${dbPort}/${dbName}/${dbUser}"
    $explicit = "Host=$dbHost;Port=$dbPort;Database=$dbName;Username=$dbUser"   # no password
    $connection = "$explicit;Password=$($parts['password'])"                    # rebuilt: only what was validated
    # no inherited connection setting may reach dotnet: these names all feed ASP.NET Core connection strings
    foreach ($name in @([Environment]::GetEnvironmentVariables().Keys | Where-Object { $_ -match '(?i)connectionstrings|connstr_' })) { [Environment]::SetEnvironmentVariable($name, $null) }

    # ---- 3. PostgreSQL and the database -----------------------------------------------------------------------------
    $psql = Join-Path $PostgresBin 'psql.exe'; $pgIsReady = Join-Path $PostgresBin 'pg_isready.exe'
    foreach ($tool in @($psql, $pgIsReady)) { if (-not (Test-Path -LiteralPath $tool -PathType Leaf)) { Stop-Local "PostgreSQL 17 tool not found: $tool (set -PostgresBin)." } }
    # these variables could redirect libpq to another server than the one named above
    foreach ($name in @('PGHOST', 'PGHOSTADDR', 'PGPORT', 'PGDATABASE', 'PGUSER', 'PGSERVICE', 'PGSERVICEFILE', 'PGOPTIONS')) { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
    & $pgIsReady -q -h $dbHost -p $dbPort
    if ($LASTEXITCODE -ne 0) { Stop-Local "PostgreSQL does not answer on ${dbHost}:${dbPort}; start the server first." }
    $env:PGPASSWORD = $parts['password']
    # SQL goes through standard input: Windows PowerShell 5.1 drops double quotes in native command arguments.
    function Invoke-Sql([string]$Sql) {
        $rows = @($Sql | & $psql -X -A -t -q -w -v ON_ERROR_STOP=1 -h $dbHost -p $dbPort -U $dbUser -d $dbName -f -)
        if ($LASTEXITCODE -ne 0) { Stop-Local "the database '$dbName' does not exist, rejects the credentials or cannot be queried; this script never creates a database." }
        return @($rows | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() })
    }
    $probe = @(Invoke-Sql 'select 1;')
    if ($probe.Count -ne 1 -or $probe[0] -ne '1') { Stop-Local "the database '$dbName' cannot be queried." }
    # the server's own account of what it is: a forwarded port or another database than the named one is refused
    $identity = [string](@(Invoke-Sql "select current_database() || '|' || current_user || '|' || current_setting('port') || '|' || coalesce(host(inet_server_addr()), '') || '|' || (select system_identifier::text from pg_control_system());")[0])
    $f = $identity.Split('|')
    if ($f.Count -ne 5 -or $f[0] -cne $dbName -or $f[1] -cne $dbUser -or $f[2] -cne "$dbPort" -or $f[3] -cne '127.0.0.1' -or $f[4] -notmatch '^\d+$') {
        Stop-Local "the server that answers is not the named target (it reports database, user, port or address differently). Port forwarding is not supported."
    }
    if ($f[4] -cne $ExpectedSystemIdentifier) { Stop-Local 'the cluster that answers does not have the expected system identifier.' }
    Write-Output "target verified: $target, cluster $($f[4])"

    # ---- 4. migrations ---------------------------------------------------------------------------------------------
    $expected = @(Get-ChildItem -LiteralPath (Join-Path $repository 'src\MixPilot.Infrastructure\Persistence\Migrations') -Filter '*.Designer.cs' -File |
        ForEach-Object { [regex]::Match((Get-Content -LiteralPath $_.FullName -Raw), '\[Migration\("([^"]+)"\)\]').Groups[1].Value } | Where-Object { $_ } | Sort-Object)
    if ($expected.Count -eq 0) { Stop-Local 'no migrations were found in the code; this checkout is incomplete.' }
    function Get-Applied {
        $exists = @(Invoke-Sql "select to_regclass('public.""__EFMigrationsHistory""') is not null;")
        if ($exists[0] -ne 't') { return }
        Invoke-Sql 'select "MigrationId" from public."__EFMigrationsHistory" order by "MigrationId";'
    }
    $applied = @(Get-Applied)
    $unknown = @($applied | Where-Object { $expected -notcontains $_ })
    if ($unknown.Count -gt 0) { Stop-Local "the database has $($unknown.Count) migration(s) that this code does not know (a newer version?); it is not started against this code." }
    for ($i = 0; $i -lt $applied.Count; $i++) { if ($applied[$i] -ne $expected[$i]) { Stop-Local 'the applied migrations are not a prefix of the code migrations in order; the database is not started.' } }
    if ($applied.Count -eq 0) {
        $foreign = [int](@(Invoke-Sql "select count(*) from pg_tables where schemaname not in ('pg_catalog', 'information_schema') and tablename <> '__EFMigrationsHistory';")[0])
        if ($foreign -gt 0) { Stop-Local "the database has $foreign table(s) but no migration history: it belongs to something else. Use a new, empty database." }
    }
    $pending = @($expected | Select-Object -Skip $applied.Count)
    if ($pending.Count -gt 0) {
        if (-not $ApplyMigrations) { Stop-Local "$($pending.Count) migration(s) are pending (next: $($pending[0])). Run again with -ApplyMigrations to apply them to this database." }
        # Both ways of naming the target are set to the same database: the design-time factory reads the environment
        # variable (it has no fallback and fails closed without it), and --connection names it explicitly. The password stays in the environment.
        $env:ConnectionStrings__MixPilot = $connection
        Push-Location $repository
        try {
            & dotnet tool restore | Out-Null
            if ($LASTEXITCODE -ne 0) { Stop-Local 'dotnet tool restore failed.' }
            & dotnet ef database update --project src/MixPilot.Infrastructure --startup-project src/MixPilot.Api --connection $explicit
            if ($LASTEXITCODE -ne 0) { Stop-Local "applying the migrations to $target failed; see the messages above." }
        }
        finally { Pop-Location; Remove-Item Env:ConnectionStrings__MixPilot -ErrorAction SilentlyContinue }
        $applied = @(Get-Applied)
        if (($applied -join '|') -ne ($expected -join '|')) { Stop-Local 'after applying, the applied migrations still differ from the code.' }
    }
    Write-Output "migrations: $($applied.Count) applied, in order, none pending ($target)"
    if ($NoStart) { Write-Output 'START OK (checks only, -NoStart)'; exit 0 }

    # ---- 5. the API --------------------------------------------------------------------------------------------------
    $mine = Get-StartedApi
    $process = $null
    if ($null -ne $mine) {
        if ($mine.Target -cne $target -or $mine.Url -ne $ApiUrl) { Stop-Local "the API this script started uses another database or address ($($mine.Target), $($mine.Url)); run -Stop first." }
        $application = $mine.Application
    }
    else {
        if (Test-PortListening $api.Port) { Stop-Local "something already listens on port $($api.Port) and this script did not start it; it is never reused or stopped." }
        New-Item -ItemType Directory -Path $localFolder -Force | Out-Null
        $application = 'mixpilot-local-' + [Guid]::NewGuid().ToString('N')
        $env:ConnectionStrings__MixPilot = "$connection;Application Name=$application"
        try {
            $process = Start-Process -FilePath 'dotnet' -ArgumentList @('run', '--project', 'src/MixPilot.Api', '--launch-profile', 'http', '--', '--urls', $ApiUrl) -WorkingDirectory $repository -WindowStyle Hidden -PassThru
        }
        finally { Remove-Item Env:ConnectionStrings__MixPilot -ErrorAction SilentlyContinue }
        [IO.File]::WriteAllText($stateFile, "$($process.Id)|$($process.StartTime.ToUniversalTime().Ticks)|$target|$ApiUrl|$application`n")
    }
    $deadline = (Get-Date).AddSeconds($WaitSeconds); $ready = 0
    while ((Get-Date) -lt $deadline) {
        $ready = Get-Status "$ApiUrl/health/ready"
        if ($ready -eq 200 -or ($null -ne $process -and $process.HasExited)) { break }
        Start-Sleep -Seconds 2
    }
    if ($ready -ne 200) { Stop-Local "the API did not become ready (last /health/ready status $ready). Run with -Stop, then follow 'Running the API by hand' in docs/local-setup.md. The API reads ConnectionStrings__MixPilot, not MIXPILOT_LOCAL_CONNECTION; without it the API stops at startup because there is no default connection." }
    # positive evidence of the effective target: the running API's own connections are on the verified server
    if ($application -notmatch '^mixpilot-local-[0-9a-f]{32}$') { Stop-Local 'the state file is damaged; run -Stop first.' }
    $sessions = [int](@(Invoke-Sql "select count(*) from pg_stat_activity where datname = current_database() and application_name = '$application';")[0])
    if ($sessions -lt 1) {
        if ($null -ne $process) { & taskkill.exe /PID $process.Id /T /F | Out-Null; Remove-Item -LiteralPath $stateFile -ErrorAction SilentlyContinue }
        Stop-Local 'the API answers, but no connection of it is on the verified database, so its real target is unknown.'
    }
    Write-Output "START OK: the API answers /health/ready on $ApiUrl (stop it with -Stop)"
    exit 0
}
catch {
    Write-Output ("START ERROR: {0}" -f $_.Exception.Message)
    exit 2
}
finally {
    $env:PGPASSWORD = $previousPassword
}
