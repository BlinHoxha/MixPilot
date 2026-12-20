# MixPilot v0.1: feature freeze and release scope

Status: feature freeze approved by the owner on 2026-12-20. Target: a **local release candidate for a single user**.
This is not a production release and the product is not publicly deployable. A hosted beta is a later phase and is not authorized.

## Baseline at the freeze

| Repository | Commit | CI |
| --- | --- | --- |
| MixPilot (backend) | `bfc46c5c52a10a690ea49c5dc2cd96d6e872b2bb` | Backend checks green (main run 50366924944) |
| MixPilot.Frontend | `670e6071e73baf11619745b758e6c52e5b5ab5fa` | Frontend checks green (main run 50614940342) |
| Framework | `138ab3654ad9ca778b4d2530bdc32662f1414612` | no CI; pinned by the backend workflow |
| AI-Framework | `a4cd8006ae8a13d26c57514638dd2bf6385d5bc4` | no CI; pinned by the backend workflow |

## In scope for v0.1 (integrated)

- Library: track CRUD, CSV import, Rekordbox collection XML import, metadata filters, duplicate detection.
- Set generation: synchronous and asynchronous (durable) jobs, prompt preview, journey comparison.
- Set Health, What-if, ranked alternatives, locks, regeneration, immutable versions and approval.
- Export as M3U8 and Rekordbox XML.
- Live next-track assistance (beta).
- Energy curves, reusable energy profiles, automatic and manual set names, library Insights.
- Rediscovery (backend and web).
- The existing web OIDC shell. Real identity-provider operation has not been verified.

## Excluded from v0.1

- Distribution of the mobile preview (it stays a development-only preview).
- SignalR, audio playback, Serato integration, conversational edits, AI naming and taste scores.
- New scoring changes, redesigns and unrelated optimizations.

## Change control during the freeze

Only these categories may change the product after the freeze, each through its own approved task record:

1. approved security remediation;
2. release-blocking defects;
3. accessibility corrections;
4. validation, documentation and release operations.

Anything else waits for a later release. A change that does not fit these categories is not made, even if it is small.

## Known limitations (documented, not blocking the local candidate)

- Browser coverage in CI is Chromium (desktop and a mobile-sized profile); Firefox, WebKit and NVDA checks are supplementary.
- Rediscovery outcomes `healthProtection` and `constraintsPreventIt` were validated with mocks only.
- A repeated curve-editor browser test is not reliably 40 of 40 under 6x CPU throttling with the default 30 second timeout (MP-TEST-001, accepted limitation); the original duplicate-dialog error did not recur.
- Dialog handling in other browser specs has not been assessed.
- The build reports the NU1903 audit warning for `System.Text.Json` 10.0.3 in the net9.0 target of `AIFramework.Azure`. MixPilot targets net10.0, whose dependency graph has no vulnerable package; the host must run .NET 10.0.16 or later. The verification of this is planned under MP-SEC-003 (Backend runtime security gate), which is not yet integrated; its supporting documentation and script do not exist yet.
- Frontend dependency advisories are tracked and remediated separately; the mobile preview's advisories are retained as an inventory.

## Data and safety rules

- Acceptance and migration testing use disposable PostgreSQL databases and synthetic or deliberately approved copied data.
- No agent connects to, inspects, migrates or backs up the owner's database without a separate explicit approval.
- Historical committed evidence (task MP-PROFILE-001, checkpoint rows of 2026-12-09) records that the migration `20261208190427_EnergyProfiles` was applied to the owner's local PostgreSQL database after a verified backup. The current state of that database has not been verified since that date.

## Release-hardening tasks

In order: MP-REL-002 (this document), MP-SEC-002 (frontend dependency remediation), MP-SEC-003 (backend runtime security gate), MP-REL-004 (local installation, backup and recovery), MP-REL-003 with MP-REL-005 (DJ acceptance, backend and frontend), MP-UX-005 (accessibility validation), then the release-candidate go/no-go review. Their records live in the coordination repository (`tasks/MixPilot/`).

## Release gates

A release candidate is declared only by the owner, after every mandatory local gate below has passed with recorded evidence. **At the time of this document none of these gates is claimed to be complete**: the baseline CI runs listed above are green, but gate G3 applies to the release commits, and every other gate is closed only by the evidence of its task. Task ids refer to records in the coordination repository (`tasks/MixPilot/`); all of them are planned or proposed unless their record says integrated.

### Mandatory local v0.1 release-candidate gates (pass or fail)

| Gate | Pass criterion | Task |
| --- | --- | --- |
| G1 Frontend dependency security | No unresolved high or critical advisory in the shipped web runtime dependencies; critical findings in active development and build tooling (for example Vite and cross-spawn) are remediated or carry an explicit reviewed exception; a full-graph report, including the mobile-preview findings, runs in CI and every exception keeps its advisory id, version, severity, dependency path and rationale | MP-SEC-002 |
| G2 Backend runtime security | The runtime that runs MixPilot is .NET 10.0.16 or later, the published API does not bundle `System.Text.Json`, the net10.0 audit graph has no vulnerable package, and the NU1903 warning for the net9.0 target of `AIFramework.Azure` stays visible and explained | MP-SEC-003 (planned, not yet integrated) |
| G3 Continuous integration | The required backend and frontend CI runs are green on the release commits | each repository's CI |
| G4 Migrations | All six migrations apply in order to a disposable PostgreSQL database and no model change is pending | MP-REL-003, MP-REL-004 |
| G5 Backup and restore | A backup and a restore are verified with disposable data (row counts and checksums equal) | MP-REL-004 |
| G6 Technical DJ workflow acceptance | The scripted acceptance scenarios, API-level and browser-level, pass repeatably on the synthetic datasets, including the Rediscovery outcome states and the fallbacks | MP-REL-003, MP-REL-005 |
| G7 Musical quality | The owner's ratings on the agreed scorecard meet the agreed threshold (proposed: an average of at least 4 of 5 with no critical musical or technical defect; to be confirmed after the first real ratings) | MP-REL-003 |
| G8 Accessibility | The core flow works by keyboard alone, with visible focus, and the automated axe checks show no serious or critical finding on the main routes at 1440, 390 and 320 px; the partially hidden tab finding is corrected or documented | MP-UX-005 |
| G9 Local operation | Local startup, configuration and recovery are documented and have been followed on a clean setup | MP-REL-004 |
| G10 Release notes | Release notes and the known limitations of this document are published with the candidate | MP-REL-004 |

Supplementary checks, not hard local gates: a Firefox and WebKit smoke run and a basic NVDA walkthrough; their coverage limits are documented when they are run.

### Later hosted-beta requirements (not part of the local gates)

- A verified real identity provider and HTTPS hosting.
- The full high and critical dependency graph, including the mobile preview, made blocking in CI.
- The deferred AI-Framework `System.Text.Json` pin for the net9.0 target, reassessed if the actual exposure changes.
- Rate limiting, structured logging and hosting artifacts.
- Wider browser and device coverage and multi-user testing.
- Any change to a real database remains a separate owner-approved operation.
