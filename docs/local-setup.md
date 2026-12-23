# MixPilot local setup, migrations, backup and recovery (v0.1)

For one user on one Windows machine. This is not a hosted or multi-user deployment.

## Read this first

> **Port `5432` and the database name `mixpilot` are rejected.** The scripts refuse them and there is no switch that changes this.
> **The repository's `compose.yaml` is not part of the supported setup:** it is a development example (password from `MIXPILOT_DEV_POSTGRES_PASSWORD`, `127.0.0.1` port 55436 by default, database `mixpilot_dev`) that has not been validated with Docker Compose or with these scripts. Docker Compose, Visual Studio F5 and a plain `dotnet run` or `dotnet ef` are not supported ways to start or migrate.

- The repository holds no default connection: `appsettings.Development.json` has no connection string, the API stops at startup without `ConnectionStrings__MixPilot`, and `dotnet ef` refuses to run without it. Whatever you set there is what a plain `dotnet ef database update` or `dotnet run` acts on, so never run them against a database you have not verified.
- **A port or a database name does not show who owns a database or that its data is disposable.** The scripts check that the server which answers is the cluster you identified.
- **Restore only creates a new database.** The script's own commands never drop, replace or write into an existing one.
- **Restore only backups you created yourself.** Restoring runs the archive's SQL with your database role's privileges, and a manipulated archive could harm other databases that role owns (section 8).
- **Restoring does not switch the application over.** You change the connection yourself (section 8).
- **Backups are not encrypted.**
- **Stop application writes while you back up.**
- **The runtime security gate is a mandatory manual check.** CI does not run it.

## 1. Supported configuration

Exactly this is supported in v0.1:

| Setting | Value |
| --- | --- |
| PostgreSQL | 17, a dedicated cluster you create with `initdb` (section 3) |
| Server address | `127.0.0.1` only, port `55442` |
| Database | `mixpilot_local` (restored copies: another new name) |
| Database user | `mixpilot_app`: password login, may create databases, not a superuser |
| Cluster identity | the system identifier read with `pg_controldata`, required by all three scripts |
| Connection | `MIXPILOT_LOCAL_CONNECTION`, set in the current PowerShell session |
| API | `http://localhost:5290`, `http` launch profile (Development identity and Swagger are on) |

The scripts may accept other ports and names, but those are not supported: they were not validated as an installation.

### How far this was validated

| Label | Meaning |
| --- | --- |
| Rehearsed | The commands below were run on Windows 11 with Windows PowerShell 5.1, a Polish system locale and PostgreSQL 17.2, against a throwaway cluster, from a fresh clone. Password prompts and the user folder were replaced for unattended running. |
| Inspected | Read in the source, not run. |
| Not validated | Neither. |

Sections 2 to 9 are rehearsed unless a line says otherwise.

## 2. Prerequisites

| Item | Requirement |
| --- | --- |
| .NET | .NET 10 SDK; `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 10.0.16 or later |
| Sibling checkouts | `Framework` and `AI-Framework` next to this repository (the build references them) |
| PostgreSQL | 17 binaries, in `C:\Program Files\PostgreSQL\17\bin` or set `$PgBin` |
| Internet | for the first package restore |

Run all commands from the repository folder, in one PowerShell session. First set the values the later commands use:

<!-- run: settings -->
```powershell
$PgBin = 'C:\Program Files\PostgreSQL\17\bin'
$MixPilotHome = "$env:LOCALAPPDATA\MixPilot"
$PgData = "$MixPilotHome\pgdata"
$Backups = "$MixPilotHome\backups"
```

### Runtime security gate (mandatory)

<!-- run: gate -->
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Test-RuntimeGate.ps1
```

Exit code 0 means the installed runtimes pass. `Start-Local.ps1` runs it every time and cannot skip it. A patched SDK does not prove a patched deployment runtime: run the gate on the machine that runs the application, and with `-PublishPath` for a published folder (inspected). See `docs/security-runtime-gate.md`. The `-ExecutionPolicy Bypass` form is used because a policy such as AllSigned blocks unsigned scripts.

### Build

<!-- run: build -->
```powershell
dotnet tool restore
dotnet restore MixPilot.sln
dotnet build MixPilot.sln
```

Two `NU1903` warnings about `System.Text.Json` from `AIFramework.Azure` are expected and stay visible.

## 3. Create your cluster (once)

Stop here if the port is taken or the folder exists; do not reuse either.

<!-- run: precheck -->
```powershell
if (@([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object { $_.Port -eq 55442 }).Count) { throw 'port 55442 is in use' }
if (Test-Path -LiteralPath $PgData) { throw "$PgData already exists" }
New-Item -ItemType Directory -Path $MixPilotHome -Force | Out-Null
```

Create the cluster. You are asked to choose the password of its `postgres` superuser:

<!-- run: cluster -->
```powershell
& "$PgBin\initdb.exe" -D $PgData -U postgres --encoding=UTF8 --locale=C --auth-host=scram-sha-256 --auth-local=scram-sha-256 --pwprompt
Add-Content -LiteralPath "$PgData\postgresql.conf" -Value "listen_addresses = '127.0.0.1'", "port = 55442"
& "$PgBin\pg_ctl.exe" -D $PgData -l "$MixPilotHome\postgres.log" -w start
```

After a restart of the computer, start the server again with the last line. To stop it:

<!-- run: server-stop -->
```powershell
& "$PgBin\pg_ctl.exe" -D $PgData -m fast -w stop
```

## 4. Record the cluster identifier

This reads the data folder on disk, not the network, so it cannot be answered by some other server:

<!-- run: identifier -->
```powershell
$env:LC_MESSAGES = 'C'
$SystemIdentifier = ((& "$PgBin\pg_controldata.exe" -D $PgData | Select-String '^Database system identifier') -split ':')[1].Trim()
$SystemIdentifier
```

Run it in every new session. **Never take the number from a script's output or from a server you are about to trust.** If you cannot read the data folder of a cluster, that cluster is not supported. A new `initdb` gives a new number.

## 5. Create the user and database (once)

<!-- run: admin-password -->
```powershell
$secret = Read-Host 'Password of the postgres superuser' -AsSecureString
$env:PGPASSWORD = [Net.NetworkCredential]::new('', $secret).Password
```

`createuser` asks you to choose the password of `mixpilot_app`. Avoid `;` and quotes in it.

<!-- run: role -->
```powershell
& "$PgBin\createuser.exe" -h 127.0.0.1 -p 55442 -U postgres --pwprompt --createdb --no-superuser --no-createrole mixpilot_app
& "$PgBin\createdb.exe" -h 127.0.0.1 -p 55442 -U postgres -O mixpilot_app -T template0 -E UTF8 mixpilot_local
Remove-Item Env:PGPASSWORD
```

## 6. Start the backend

Set the connection. The password is read without echo and stays out of the command history:

<!-- run: connection -->
```powershell
$secret = Read-Host 'Password of mixpilot_app' -AsSecureString
$AppPassword = [Net.NetworkCredential]::new('', $secret).Password
$env:MIXPILOT_LOCAL_CONNECTION = "Host=127.0.0.1;Port=55442;Database=mixpilot_local;Username=mixpilot_app;Password=$AppPassword"
```

The connection has exactly these five keys, without quotes. `localhost` is not accepted as the database host.

<!-- run: start -->
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Local.ps1 -ApplyMigrations -ExpectedSystemIdentifier $SystemIdentifier
```

It runs the gate, checks the server's identity, applies pending migrations, starts the API, waits for `/health/ready` and checks that the API's own connections are on that server. The last line begins `START OK`. Running it again changes nothing and reports the running API. `-NoStart` stops after the checks; without `-ApplyMigrations` pending migrations are refused.

Health:

<!-- run: health -->
```powershell
(Invoke-WebRequest -UseBasicParsing http://localhost:5290/health/live).StatusCode
(Invoke-WebRequest -UseBasicParsing http://localhost:5290/health/ready).StatusCode
```

`/health/ready` means the database is reachable with no pending migration. `/health/live` checks nothing beyond the process. A `200` shows that *something* on port 5290 answers, not that it is the process you just started.

Stop the API:

<!-- run: api-stop -->
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Local.ps1 -Stop
```

#### Running the API by hand

`Start-Local.ps1` does not capture the API's log. To see it, run the API yourself. The API reads `ConnectionStrings__MixPilot`. It does **not** read `MIXPILOT_LOCAL_CONNECTION`, and without the former the API stops at startup because there is no default connection. Never type `dotnet run` on its own.

**Port 5290 must be free first.** An API that is already running keeps answering on that address, possibly from another database, while a new one fails to start. This only lists what listens there; it changes nothing:

```powershell
Get-NetTCPConnection -LocalPort 5290 -State Listen -ErrorAction SilentlyContinue | ForEach-Object { Get-Process -Id $_.OwningProcess | Select-Object Id, ProcessName, StartTime }
```

No output means the port is free. Otherwise find out what is listed before doing anything: end an API started by `Start-Local.ps1` with `Start-Local.ps1 -Stop`, and one you started in another window with Ctrl+C in that window. If you do not know what it is, leave it running and do not start a second API. Never end a process you did not start.

With `MIXPILOT_LOCAL_CONNECTION` and `$SystemIdentifier` set as above, paste this whole block. It starts the API only if the target was verified and the port is free:

<!-- run: manual -->
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Local.ps1 -NoStart -ExpectedSystemIdentifier $SystemIdentifier
if ($LASTEXITCODE -ne 0 -or -not $env:MIXPILOT_LOCAL_CONNECTION) {
    Write-Warning 'The target was not verified: the API was not started.'
} elseif (@([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object { $_.Port -eq 5290 }).Count) {
    Write-Warning 'Port 5290 is already in use: the API was not started. See what is listening before doing anything.'
} else {
    Get-ChildItem Env: | Where-Object { $_.Name -match 'ConnectionStrings|CONNSTR_' } | ForEach-Object { Remove-Item "Env:$($_.Name)" }
    $env:ConnectionStrings__MixPilot = $env:MIXPILOT_LOCAL_CONNECTION
    try { dotnet run --project src/MixPilot.Api --launch-profile http }
    finally { Remove-Item Env:ConnectionStrings__MixPilot }
}
```

Your API is running only if its own window reports that it is listening on `http://localhost:5290`. If it reports that the address is already in use, it did not start, even if a health request still answers.

The password stays in the environment of this session and of the API; it is not on a command line. Stop the API with Ctrl+C. Status: the block without the port check was rehearsed with the API started in the background; the port check was tested with a stand-in listener and no database.

### Migrations

`InitialMixPilot`, `SetApproval`, `IdempotencyRecords`, `SetGenerationJobs`, `TrackMetadata`, `EnergyProfiles`, in this order. The API does not migrate on startup. A database with an unknown migration, another order, or tables without a migration history is refused. Back up before applying migrations to a database that holds data.

### Web app

Start it separately, in the frontend repository:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\Run.ps1 dev
```

It serves port 5173 and calls `http://localhost:5290`. Status: inspected, not run. Only the API's acceptance of that web origin was rehearsed.

## 7. Back up

Stop the API first (section 6), so that nothing writes during the backup. Leave PostgreSQL running.

<!-- run: backup -->
```powershell
$env:PGPASSWORD = $AppPassword
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Backup-Database.ps1 -Database mixpilot_local -Port 55442 -User mixpilot_app -ExpectedSystemIdentifier $SystemIdentifier -PostgresDataDirectory $PgData -BackupFolder $Backups
```

Each backup is three files: `.dump`, `.dump.sha256` and `.dump.tables.json`. Keep them together.

Also keep a further protected copy that neither the API nor the database role can write to, for example on a drive you disconnect afterwards. Permissions on the same Windows account do not separate the API from your files.

`$Backups` is the standard folder, `%LOCALAPPDATA%\MixPilot\backups`. A new folder is restricted to you, SYSTEM and Administrators. A folder that grants anyone else access is refused, as is one inside a Git repository or the PostgreSQL data folder, behind a junction or symbolic link, or on a network or substituted drive. **The dumps are not encrypted.** Nothing is deleted automatically.

The rehearsal used a temporary folder in place of the standard one, so whether an already existing standard folder passes the permission check is not validated.

## 8. Restore into a new database

> **Trusted backups only.**
> - Restoring executes what the archive contains, with the privileges of the PostgreSQL role you name. `mixpilot_app` owns your databases and may create databases.
> - A manipulated or untrusted archive can alter or delete objects, data and whole databases that role owns, including the database you backed up. The script issues no such command itself, but it cannot make the archive's SQL harmless.
> - The checksums detect accidental damage. They are not proof of where a backup came from or that nobody changed it: whoever can change the archive can change the checksums too.
> - Restore only backups you created with these scripts and kept under your control. **Do not restore a downloaded, received or otherwise untrusted archive.**

<!-- run: restore -->
```powershell
$Dump = (Get-ChildItem -LiteralPath $Backups -Filter 'mixpilot_local-*.dump' | Sort-Object Name | Select-Object -Last 1).FullName
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Restore-Database.ps1 -BackupFile $Dump -TargetDatabase mixpilot_restored -Port 55442 -User mixpilot_app -ExpectedSystemIdentifier $SystemIdentifier
```

The target must not exist, not even empty. The script checks the SHA-256 and manifest, creates the database, restores and compares the migration list and every table. If it fails it exits nonzero; a database it created is then incomplete, so do not use it. It never removes a database. The script itself does not change the source database or the backup files.

**Cutover is manual.** After `RESTORE OK`, with the API stopped, point the connection at the new database and start without applying migrations:

<!-- run: cutover -->
```powershell
$env:MIXPILOT_LOCAL_CONNECTION = "Host=127.0.0.1;Port=55442;Database=mixpilot_restored;Username=mixpilot_app;Password=$AppPassword"
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Local.ps1 -ExpectedSystemIdentifier $SystemIdentifier
```

Check your data in the application and keep the old database until you are satisfied. The environment variable lasts only for this session: in later sessions, set the name of the database you now use.

When you are done:

<!-- run: clear -->
```powershell
Remove-Item Env:PGPASSWORD, Env:MIXPILOT_LOCAL_CONNECTION -ErrorAction SilentlyContinue
```

## 9. Troubleshooting

| Message contains | What to do |
| --- | --- |
| `runtime security gate failed` | Install .NET 10.0.16 or later. |
| `are not supported` | Port 5432 or database `mixpilot`. Use the supported configuration. |
| `ExpectedSystemIdentifier is required` | Run section 4. |
| `does not have the expected system identifier` | Another cluster answers on that port. Stop and find out why; do not copy its number. |
| `is not the named target` | A forwarded port or proxy answers. |
| `does not answer` | Start PostgreSQL (section 3). |
| `rejects the credentials` | Check database, user and password. |
| `migration(s) are pending` | Add `-ApplyMigrations`, after a backup if the database holds data. |
| `does not know` / `not a prefix` | The database does not match this checkout. Do not force it. |
| `belongs to something else` | Use a new, empty database. |
| `already listens on port` | Another program uses port 5290. Identify it first (section 6, "Running the API by hand"); end it only if you started it. |
| `did not become ready` | Run `-Stop`, then use "Running the API by hand" (section 6) to read its log. Do not type `dotnet run` on its own. |
| `already exists. Restore only creates` | Choose a database name that does not exist. |
| `the backup folder is not private` | Fix the folder's permissions. |

## 10. Automated rehearsal

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Test-LocalRecovery.ps1
```

It creates its own cluster under `%TEMP%` on a random port, never touches your cluster or backups, and ends with `result: <n> passed, 0 failed`. It keeps its report, log and backups; delete that folder yourself. Run it only from a checkout with no API started by `Start-Local.ps1`.

## 11. Not validated

The password prompts typed by a person; the standard backup folder; a restart of Windows itself; a machine without the SDK and PostgreSQL already installed; the web app; another PostgreSQL version, port or database name as an installation; an existing PostgreSQL service; containers; upgrading a database that holds real data; PowerShell 7; other operating systems; large libraries; a full disk; writes during a backup; a published or hosted deployment.
