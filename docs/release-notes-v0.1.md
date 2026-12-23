# MixPilot v0.1 release notes (draft)

A local, single-user candidate. It is not a hosted or public beta, and these notes do not declare a release.

Scope and feature freeze: `docs/release-v0.1-scope.md`.

## Included

Library import, set building and approval, curve editing, energy profiles and Rediscovery.

## Security

- The backend runtime security gate requires .NET runtimes 10.0.16 or later. It is a mandatory manual check (`docs/security-runtime-gate.md`); CI does not run it.
- Two `NU1903` warnings from `AIFramework.Azure` (`System.Text.Json` 10.0.3) stay visible by decision.
- The frontend repository enforces its own dependency audit policy.

## Supported local installation

One configuration: a dedicated PostgreSQL 17 cluster on `127.0.0.1:55442`, database `mixpilot_local`, user `mixpilot_app`, with the cluster's system identifier required by the operation scripts. See `docs/local-setup.md`.

## Backups: trusted only

- Restore only backups you created with these scripts and kept under your control. Downloaded or externally supplied archives are not allowed.
- Restoring executes the archive's SQL with the privileges of the configured PostgreSQL role. A manipulated archive may affect any database or object that role can access.
- The checksums are not proof of authenticity, and the script cannot guarantee that the SQL in an archive is harmless.
- Backups are not encrypted.
- The script's own operations do not replace an existing database.

## Limitations

- **Port 5432 and a database named `mixpilot` are rejected.**
- **The repository's `compose.yaml` is a development example only** (no committed password, `127.0.0.1` port 55436 by default, database `mixpilot_dev`); it is not validated with these scripts and is not a supported path.
- The repository holds no default database connection: the API and `dotnet ef` need an explicit `ConnectionStrings__MixPilot` (MP-SEC-008). Visual Studio F5 and `dotnet user-secrets` are not verified.
- The restore script only creates a new database. Restoring does not switch the application's configuration.
- Backups are not encrypted and are not scheduled or deleted automatically.
- Stop application writes while backing up.
- A port or database name does not establish who owns a database.
- One user; the `http` profile uses the Development identity and serves Swagger.
- No hosted deployment or rate limiting.
- Recovery was rehearsed with synthetic data only; see "Not validated" in `docs/local-setup.md`.
- Acceptance by a real DJ and accessibility acceptance are still open.
