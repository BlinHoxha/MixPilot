# MixPilot

Personal music-library management and deterministic DJ set planning, built on the sibling **Framework** repository. This is the first backend increment of the AI DJ Multi-Source platform. The React web app and Expo mobile preview live in the sibling `MixPilot.Frontend` repository.

Release scope and feature freeze for v0.1 (a local, single-user release candidate): see [docs/release-v0.1-scope.md](docs/release-v0.1-scope.md).

Mandatory manual release-candidate check of the .NET 10 runtime, published artifacts and the retained NU1903 warning (not enforced by CI): see [docs/security-runtime-gate.md](docs/security-runtime-gate.md).

## Included

- ASP.NET Core API with versioned `/api/v1` routes and generated OpenAPI.
- Shared request/response DTOs, Framework `CommonResult<T>` and `PageResponse<T>`, structured Problem Details, bounded pagination, and optimistic concurrency.
- Owner-isolated track metadata CRUD, authorization declarations, duplicate detection, collections and DJ profiles.
- Atomic CSV imports of up to 500 records and Rekordbox XML imports of up to 5,000 tracks; synthetic sample catalogs.
- BPM, Camelot key, genre and energy scoring; whole-track duration planning; explicit rights filtering.
- Saved sets, manual reorder/remove/replace/lock, regeneration around locked positions, and immutable version snapshots.
- Optional set explanations through Framework KnowledgeAnswerService and IChatModel, with owner-scoped evidence and citations.
- Dedicated owner-scoped repositories and typed services; Framework supplies the lean persistence context.
- PostgreSQL persistence and initial EF migration. No data is stored in an in-memory production repository.
- JWT bearer authentication integration; one fixed demo identity only when explicitly enabled in Development.
- Unit, relational integration, concurrency, architecture and OpenAPI drift tests.

The set builder accepts structured requirements and natural-language prompt previews. Durable set-generation jobs are available to the web client. Audio processing, SignalR, external sources, personalization, export, marketplace and automatic mixing remain future increments. `/api/v1/capabilities` exposes this distinction to clients.

## Repository layout

```text
repos/
  Framework/                 shared foundation, separate repository
  AI-Framework/              independent AI libraries, separate repository
  MixPilot/
    MixPilot.sln
    src/
      MixPilot.Api/          HTTP, authentication, composition, OpenAPI
      MixPilot.Contracts/    public client contracts; no EF or domain entities
      MixPilot.Domain/       entities, rights and deterministic DJ engine
      MixPilot.Application/  use cases and persistence/provider interfaces
      MixPilot.Infrastructure/ PostgreSQL and FrameworkDbContext implementation
    tests/MixPilot.Tests/
    docs/                    architecture, requirements and OpenAPI snapshot
    samples/                 synthetic metadata only
    scripts/
```

`FrameworkRoot` defaults to `../Framework`. Override it at build time if your checkout layout differs:

```powershell
dotnet build MixPilot.sln -p:FrameworkRoot=C:\path\to\Framework
```

MixPilot references Framework's domain base, common contracts and lean persistence context. DJ business rules and authorization remain application-owned. AI-Framework's document Q&A pipeline is reused for explanations, while musical scoring remains in the deterministic DJ engine. See [layering and AI integration](docs/layering-and-ai.md).

## Build and test

Build and run MixPilot with the .NET 10 SDK and runtime. The .NET 9 runtime is no longer needed for MixPilot; the sibling Framework repository supplies its net10.0 target.

```powershell
dotnet restore MixPilot.sln
dotnet build MixPilot.sln --no-restore
dotnet test MixPilot.sln --no-build
```

The default integration tests run against a disposable SQLite relational database with test-only UTC/decimal conversions. PostgreSQL migration SQL and model drift are tested without connecting to a server. The opt-in PostgreSQL suite below exercises the production provider locally; a migration/application smoke test is still required in your deployment environment.

MixPilot uses `Framework.Persistence` directly. Its application and infrastructure projects do not reference Framework's legacy mapping facades.

## PostgreSQL integration tests

Install PostgreSQL 17 binaries (default `C:\Program Files\PostgreSQL\17\bin`), then run from the repository root:

```powershell
./scripts/Test-Postgres.ps1
# Optional: -PostgresBin <bin-folder> -Port 55434 -Configuration Release -TestFilter 'FullyQualifiedName~PostgresIntegrationTests'
```

The script creates a disposable cluster under `.local/postgres-<guid>`, bound only to `127.0.0.1` on port 55434 by default, with a random password and SCRAM authentication. It leaves the installed service, port 5432 and the compose database untouched. It stops its cluster, deletes its password file and restores the previous test environment variable on exit; data and logs remain under the ignored `.local/` directory for diagnosis.

Each PostgreSQL test creates, migrates and drops its own `mixpilot_test_<guid>` database. The suite covers migrations/model drift, concurrent job claims and locked rows, lease renewal/reclaim/exhaustion/cancellation, transactional set rollback, revision conflicts, idempotency and owner isolation. Without `MIXPILOT_TEST_POSTGRES`, these tests are reported as skipped with the variable name in the reason. For a separately provisioned disposable server, that variable must contain a maintenance connection string whose user can create and drop databases. Hosted CI continues to run the default suite without a live PostgreSQL server.

## Continuous integration

The [Backend checks workflow](.github/workflows/backend.yml) runs on pushes and pull requests.
It restores local tools and the solution, builds in Release, runs tests (including the OpenAPI drift check), and checks for pending EF model changes.
The job checks out MixPilot, Framework, and AI-Framework as sibling folders so the solution's project references resolve.
Framework is pinned to `138ab3654ad9ca778b4d2530bdc32662f1414612`; AI-Framework is pinned to `a4cd8006ae8a13d26c57514638dd2bf6385d5bc4`.
To update either tested dependency, change `FRAMEWORK_REF` or `AI_FRAMEWORK_REF` in the workflow in the same commit as the MixPilot change that needs it.

## Start locally

> **WARNING: port 5432 and a database named `mixpilot` may be your existing database.**
> The repository no longer contains a default connection string. The API (Visual Studio F5 or `dotnet run`) stops at startup unless `ConnectionStrings__MixPilot` (in Development, alternatively a `dotnet user-secrets` value) names a database explicitly, and `dotnet ef` refuses to run unless the environment variable `ConnectionStrings__MixPilot` does. Whatever you name there is what they act on: never point them at a database you do not intend to change.

**Follow [docs/local-setup.md](docs/local-setup.md).** It is the authoritative local installation guide: a dedicated PostgreSQL 17 cluster, a connection that is verified before use, and `scripts/Start-Local.ps1`, which applies migrations only to that verified target.

- Do not run `dotnet ef database update` yourself. The guide applies migrations with `Start-Local.ps1 -ApplyMigrations`, after checking the target.
- Visual Studio F5 and a plain `dotnet run` do **not** use the guide's database unless you set `ConnectionStrings__MixPilot` yourself; `MIXPILOT_LOCAL_CONNECTION` does not affect them. Without an explicit, valid value the API stops at startup with "Database configuration is invalid" and uses no default. In Development a user secret can hold it (`dotnet user-secrets set "ConnectionStrings:MixPilot" "<connection string>" --project src/MixPilot.Api`); neither user secrets nor Visual Studio F5 have been verified.
- `compose.yaml` is a local-development example with no committed password: set `MIXPILOT_DEV_POSTGRES_PASSWORD` first; it binds `127.0.0.1`, port 55436 by default, with database and user `mixpilot_dev`. It has not been validated with Docker Compose or with the local-operations scripts and is not part of the supported setup.
- With the API running, Swagger is at `http://localhost:5290/swagger`.

The API does not apply migrations on startup.

The Development profile signs every request in as one demo user. Never expose it as a multi-user service. To use real identity, disable `Authentication__UseDevelopmentIdentity` and configure `Authentication__Authority` and `Authentication__Audience`. The authority must use HTTPS and issue `iss` and `sub` claims. Registration, password management and OIDC web/mobile flows belong to the selected identity provider and future clients.

## Try the first product loop

> **These steps write data into whichever database the running API uses.** `Import-SampleLibrary.ps1` adds sample tracks through the API at `-BaseUrl` (default `http://localhost:5290`), and generating or editing sets saves them. Neither can tell which database is behind that address. Continue only if you started the API as described in [docs/local-setup.md](docs/local-setup.md), with a database you are willing to fill with sample data.

With that API running:

```powershell
./scripts/Import-SampleLibrary.ps1
```

Then submit this body to `POST /api/v1/sets/generate` in Swagger:

```json
{
  "name": "One-hour practice",
  "requirements": {
    "durationSeconds": 3600,
    "minBpm": 120,
    "maxBpm": 130,
    "genre": "House",
    "energyCurve": "gradualBuild",
    "mode": "planning",
    "territory": "HU",
    "excludedTrackIds": []
  }
}
```

Keep the returned set ID and revision. `PUT /api/v1/sets/{id}/tracks` accepts the complete desired track order and locked track IDs. It supports reorder, removal and replacement with eligible personal-library tracks. `POST /api/v1/sets/{id}/regenerate` preserves locked positions. Every edit creates a new recoverable version. A stale `expectedRevision` returns HTTP 409.

The engine uses a deterministic greedy heuristic, not a global optimizer. It considers tracks with known BPM and energy, uses exact case-insensitive genre/mood constraints, and fills up to 110% of the target duration. Underfilled results carry warnings. Durations are sums of whole tracks, not rendered-mix durations. Assess musical quality with real DJ listening tests.

## Web and mobile handoff

Rekordbox collections can be imported as raw XML at
`POST /api/v1/imports/rekordbox?authorizationConfirmed=true` (16 MiB limit). See the
[mapping and retry rules](docs/api-contract.md#rekordbox-collection-xml-import) and the synthetic
[`samples/rekordbox-sample.xml`](samples/rekordbox-sample.xml). File locations are metadata only.

The sibling `MixPilot.Frontend` workspace has a React web app and Expo mobile preview. Both use this API through its checked-in `docs/openapi.json` snapshot and generated client. See the [API contract](docs/api-contract.md) and [OpenAPI document](docs/openapi.json). No frontend toolchain is required to build this backend.

After an intentional contract change, run `./scripts/Export-OpenApi.ps1`, review the schema diff, then run the tests. The normal test suite fails when the generated contract drifts from the snapshot. Update the frontend's checked-in snapshot and regenerate its TypeScript client separately.

See [implementation status](docs/implementation-status.md) for requirement coverage and [architecture decisions](docs/architecture.md) for the next increments.

AI libraries now come from the sibling AI-Framework repository. AIFrameworkRoot defaults to ../AI-Framework and can be overridden alongside FrameworkRoot. Shared source projects are included in the solution so Release builds use consistent configurations. AI-Framework owns provider configuration and deployment modules; Framework owns general persistence/web conventions.

For local structured prompt interpretation, run `ollama pull qwen3:4b` and set `$env:AI__Provider = "Ollama"` before starting the API in Development. The `AI:Ollama` defaults in `appsettings.Development.json` target `http://localhost:11434/`; only loopback endpoint roots are accepted. Ollama is Development-only and is not the default. Set explanations continue to use the Local extractive model. Restore `AI__Provider=Local` when Ollama is unavailable.
