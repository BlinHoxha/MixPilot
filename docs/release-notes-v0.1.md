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

## Limitations

- **Port 5432 and a database named `mixpilot` are rejected.**
- **The repository's `compose.yaml` (port 5432) is not compatible** and is not a supported path.
- Restore is non-destructive: it only creates a new database. Restoring does not switch the application's configuration.
- Backups are not encrypted and are not scheduled or deleted automatically.
- Stop application writes while backing up.
- A port or database name does not establish who owns a database.
- One user; the `http` profile uses the Development identity and serves Swagger.
- No hosted deployment or rate limiting.
- Recovery was rehearsed with synthetic data only; see "Not validated" in `docs/local-setup.md`.
- Acceptance by a real DJ and accessibility acceptance are still open.
