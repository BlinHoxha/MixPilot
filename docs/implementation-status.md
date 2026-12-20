# Functional requirement coverage

Source: `AI_DJ_Multi_Source_Platform_Functional_Implementation_Plan.pdf` v2.0 and `DJ_AI_Platform_Frontend_Management_Architecture.pdf`.

This increment is a functioning **backend foundation and personal-library planning slice**, not completion of all MVP/UI or future phases.

Release scope and feature freeze for v0.1: see [release-v0.1-scope.md](release-v0.1-scope.md).

| Functional requirements | Status in this increment |
| --- | --- |
| FR-001 authentication | JWT integration and owner isolation; external identity provider and signup clients still to configure |
| FR-002 DJ profile | Basic display name, genre, BPM range, vocal preference; richer profile later |
| FR-003 personal library | Metadata CRUD, search/pagination and owner isolation |
| FR-004 upload/registration | Authorized metadata registration only; no media upload |
| FR-005 bulk import | Atomic bounded CSV import and Rekordbox collection XML import (up to 5,000 tracks, 16 MiB); Mixed In Key comment energy and file-location metadata; Serato and playlist import later |
| FR-006 duplicate detection | Normalized artist/title/version detection; explicit keepDuplicate on manual writes; no merge workflow |
| FR-007 track metadata | Artist/title/version, duration/BPM/key/energy/genre/mood/vocals; album, label, release date, subgenre and tags; frontend editing in MP-FE-003 |
| FR-008 audio analysis | Deferred; manual metadata supported |
| FR-009 collections | Ordered owner-scoped collections and revisioned membership |
| FR-010–019 sources/discovery/identity | Source and rights types established; live adapters, inbox and normalization workflows deferred |
| FR-020–021 natural language | Model-backed set-intent preview with owner-scoped vocabulary, validated requirements and bounded interpretation assumptions; mood/vocals retained only when explicitly mentioned in the prompt; web builder fills editable requirements for durable or synchronous generation |
| FR-022 manual controls | Duration/BPM/energy/genre/mood/vocals/territory/exclusions; optional custom energy journeys with 2–12 control points and five presets as editable points; owner-scoped reusable energy profiles and request-time generation resolution; frontend editor and multi-source controls later |
| FR-023 candidate pool | Personal-library candidates, bounded at 5,000; owner-scoped read-only cumulative eligibility diagnostics and blocking-filter messages; multi-source identity resolution later |
| FR-024 rights filter | Planning/Mixable eligibility, license windows and territories; permissions fail closed |
| FR-025–028 musical compatibility | Deterministic filtering, BPM/graded Camelot distance/energy/genre scoring and energy curves; directional +7 key moves and three-level key reasons |
| FR-029–031 taste/recency/source scores | Deferred |
| FR-032 optimization | Bounded greedy sequence with duration limits; deterministic best/different-opening/different-path journeys with optional 0.15 track-ranking penalty and synchronous variant save; global/hybrid optimization deferred |
| FR-033 results | Ordered snapshots, source/availability/rights, BPM/key/energy and concise reasons; computed 0–100 set health with weighted harmonic, energy, BPM and artist diversity scores, grades and per-transition flags; three read-only journey drafts with health, overlap and duplicate/quality notes |
| FR-034 missing tracks | Deferred until external references are enabled |
| FR-035 lock | Locked positions preserved during regeneration; unavailable locks fail explicitly |
| FR-036 replace | Manual eligible replacement and ranked alternative suggestions for the latest version, including the current track's score/reasons baseline and predicted overall health with its delta; predictions retain the other tracks' saved snapshots; live next-track ranking is available separately under FR-040; taste/recency signals later |
| FR-037 conversational editing | Deferred |
| FR-038 versions | Immutable recoverable versions after edits/regeneration with stored selection provenance: generated, journey (variant), regenerated, manual edit or accepted suggestion (position, optional predicted and server-computed actual health); legacy versions read unknown |
| FR-039 explanation | Deterministic reasons and snapshot health breakdown with per-track energy/curve targets and coverage warnings (metadata planning score, not audio analysis), plus Framework grounded-answer service with citations; local extractive provider by default in Development, configurable Azure provider not live-tested |
| FR-040 live recommendations | Beta owner-scoped next-track ranking from the now-playing track; strict up/down energy direction with reported fallback, unchanged hold ranking, BPM window, played-track exclusions and current Planning rights; read-only, no persisted play history or playback |
| FR-041–048 advanced intelligence/discovery/acquisition | Deferred |
| FR-049 DJ software export | Owner-scoped M3U8 and Rekordbox XML playlist export from saved snapshots; approved version by default, otherwise latest; missing file locations reported/skipped; frontend download, Serato/Traktor, cue points and audio export deferred |
| FR-050–051 modes | Planning works; Mixable filtering exists but initial registrations have no audio grants |
| FR-052–060 artist/label/licensing/marketplace/rendering | Deferred future milestones |
| FR-061 privacy/transparency | Owner isolation and visible rights/source status; preference transparency and full deletion/retention workflows later |
| FR-062 provider policy configuration | Documented disabled-provider baseline; runtime policy registry later |

## Requirement sources

By owner decision of 2026-11-12, the MixPilot Documentation v1.2 (Multi-Device + Mobile-Ready) package is the target requirement set; source code is the truth for implemented behavior; the two PDFs in `docs/reference/` are historical inputs. The owner also decided on 2026-11-12 to keep the `expectedRevision` request field for optimistic concurrency; the v1.2 addenda's `If-Match` proposal is not adopted.

## Frontend document coverage

Implemented now in the backend: one API for both clients, DTO boundaries, metadata-only payloads, pagination, stable enums/errors/operation IDs, revision conflicts, capabilities, OpenAPI snapshot/drift checking and configurable browser CORS. The sibling `MixPilot.Frontend` repository has a React web workstation for library, collection, set planning and history workflows, an Expo companion preview for library search/details and saved-set review, a generated OpenAPI client, and shared validation. Its checked-in OpenAPI snapshot comes from this backend.

Pending in the frontend: production mobile sign-in, native secure credential storage, mobile editing/quick-save and full native device testing. Playlist download UI awaits frontend integration with the export endpoint. Audio upload/playback, SignalR and external discovery await backend capabilities.

Set-generation jobs are durable PostgreSQL rows with owner-scoped polling, leases and cancellation. Real-time notifications and other job kinds remain prepared designs for subsequent work.

D4 signal capture has started with per-version selection provenance (MP-PROV-001). These
labels record how a version was made, never confirmed playback, and add no learning or
personalization. Suggestion acceptance hints are client-supplied; frontend integration follows
in MP-FE-011. Origins are stored inside existing plan JSON, with no persistence migration.

Custom energy curves (MP-CURVE-001) add optional requirements control points shared by generation,
journeys, alternatives and health. The four linear presets have exact editable points; Wave
has a twelve-point approximation. The original preset formulas remain the default. Capability
`customEnergyCurves` and `GET /api/v1/energy-curves/presets` expose the backend feature. Points
persist inside existing version and job JSON with no migration. Reusable energy profiles
(MP-PROFILE-001) add owned, revisioned CRUD and duplication with case-insensitive name
uniqueness per owner, deterministic bounded pagination and the EnergyProfiles-only migration.
All five structured requirement entry points resolve profile ids to points before generation
or queuing; saved versions and queued jobs remain independent of later profile changes.
The frontend editor and live-data comparison remain separate work. Independent regression,
OpenAPI drift and disposable PostgreSQL migration/race verification remain with the reviewer.
Historical committed evidence (MP-PROFILE-001, checkpoint rows of 2026-12-09) records that, under separate owner R3 approvals, the migration
`20261208190427_EnergyProfiles` was applied to the owner's local PostgreSQL 17.2 database `mixpilot` after a verified backup. The current state of that
database has not been verified since that date; no agent connects to, inspects, migrates or backs it up without a separate explicit owner approval, and any
further real-database change remains a separate R3 gate.
Rolling back EnergyProfiles deletes profiles and requires a recovery plan preserving them.

Alternative journeys preview three owner-scoped drafts without saving. A chosen variant is saved
through synchronous generation and follows the current library at save time. Small-library
overlap, duplicate orders and health regressions are reported rather than hidden. Default
generation, jobs and saved-set regeneration retain their existing behavior. The web journey
picker is a separate frontend task.

Set management includes owner-scoped revisioned deletion of a set and all its versions. The same
transaction clears that owner's generation-job result links while retaining job history and
library tracks. Capabilities advertise `setDeletion` and `setEligibility`. Eligibility diagnostics
use the engine's musical and rights predicates; synchronous failures name the blocking filter,
while failed jobs retain their error code and can be explained by submitting their requirements
to the diagnostic endpoint. Frontend integration is a separate task.

Job set creation and the conditional succeeded transition commit in one database transaction. If the lease is lost before completion, the set write rolls back and a reclaimed attempt may retry. Authentication, authorization and unmatched-route status responses use `application/problem+json` regardless of the request's `Accept` header. Prompt assumptions supplied by the model are limited to five short entries; mapping default assumptions are retained.

Development can use the loopback-only AI-Framework Ollama adapter for structured set-intent previews and prompt-based jobs. Local remains the default, and set explanations remain extractive. No live Ollama service is part of the automated test suite.

## Verification and release gaps

Automatic set names and explicit renaming (MP-NAME-001) are implemented in the backend.
Capability `setNaming` advertises optional names for synchronous generation and durable jobs,
deterministic metadata naming with owner-scoped numeric suffixes, and revisioned
`PUT /api/v1/sets/{id}/name`. A rename changes no plan JSON, musical version, health, origin,
approval or historical timestamp. Existing names remain until explicitly renamed; export
file names follow the current name. Profile jobs use `Custom journey` because their saved
requirements already contain resolved points. No migration, naming provider or network call
is added. Frontend integration is MP-FE-015; AI suggestions remain deferred to MP-NAME-002.

Library insights (MP-INSIGHT-001) are implemented in the backend. Capability `libraryInsights` advertises
`GET /api/v1/insights/library/summary` and `/tracks`, which report saved-set usage (never actual
performance) with all-time classification, selected-period counts, metadata rankings and musical
activity. Counts use each saved set's approved or latest version, read from the existing plan JSON in
keyset batches; there is no migration, index or cache. An unreadable counted plan returns an
explicit incomplete result with provisional markers. Frontend work is MP-FE-016; rediscovery is
MP-REDISC-001 and builds on the same usage model.

Rediscovery (MP-REDISC-001) is implemented in the backend: an opt-in `rediscovery` requirement (capability `rediscovery`) that
prefers never-used, recently imported, forgotten or underused tracks, based on saved-set usage, with quality guards and a Set
Health protection. No migration, cache or index; history is read only when asked for, and its cost grows with the number of saved
sets. The web controls are MP-FE-017.

`Microsoft.Bcl.Cryptography` is pinned to 10.0.16 (CVE-2026-128145, MP-DEP-001), and bearer-token validation is covered by tests with locally signed tokens. Still open: `AIFramework.Azure` resolves a vulnerable `System.Text.Json` 10.0.3 (not shipped by the MixPilot API; needs an AI-Framework change), and hosts need the .NET runtime 10.0.16 or later.

Decimal BPM bounds (20–300 inclusive) are validated without integer rounding for track
create/update, library queries, DJ profiles and set requirements. Nullable track/query BPM
fields remain optional. CSV and Rekordbox import checks are unchanged.

The automated suite covers domain rules, relational CRUD and constraints, authenticated owner boundaries, duplicate/CSV validation, Rekordbox XML mapping and DTD rejection, import atomicity and limits, Kestrel request-size enforcement, stale and concurrent writes, saved versions/locks, playlist export formats and version selection, OpenAPI drift, architecture boundaries and PostgreSQL migration/model generation.

The [Backend checks workflow](../.github/workflows/backend.yml) runs on pushes and pull requests on `ubuntu-latest` with the .NET 10 SDK. It checks out MixPilot, Framework and AI-Framework as sibling folders, with the shared libraries pinned by `FRAMEWORK_REF` and `AI_FRAMEWORK_REF` in the workflow. It restores local tools and the solution, builds in Release, runs the test suite with a TRX result file, and runs `dotnet ef migrations has-pending-model-changes`. It uploads test results when a step fails. Hosted CI does not exercise a live PostgreSQL server, identity provider or external service. See the README's [Backend checks guidance](../README.md#continuous-integration) for updating the dependency pins.

Default tests use SQLite for live relational operations. An opt-in local PostgreSQL suite now covers applying all five migrations and model drift, concurrent job claims with `SKIP LOCKED`, lease renewal/reclaim/exhaustion/cancellation, transactional set creation and rollback on a lost attempt, optimistic concurrency, idempotency and owner isolation. See [PostgreSQL integration tests](../README.md#postgresql-integration-tests) for the disposable PostgreSQL 17 cluster script. These checks require a separate local run; hosted CI still has no live PostgreSQL coverage.

MixPilot targets .NET 10 and uses EF Core 10 with Npgsql 10; the .NET 9 runtime is no longer needed for MixPilot. MixPilot uses `Framework.Persistence` and its own typed services and repositories, without the legacy mapping facades. Deployment-specific PostgreSQL migration/application checks, a real identity provider, browser/mobile acceptance, external services and real music evaluation remain release gaps. The API is a development foundation, not a production launch declaration.
