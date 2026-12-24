# Shared web/mobile API contract

Both React web and React Native/Expo clients use `/api/v1`. No client-specific domain endpoints are needed. The web client may present advanced controls and the mobile client may present a smaller subset of the same requests.

## Conventions

- JSON property names and enum values use camelCase. Numeric enum values and unknown JSON properties are rejected.
- GUID identifiers are strings. Timestamps are UTC ISO-8601 values. Durations are integer seconds, BPM is numeric, energy is 1–10, keys are Camelot `1A`–`12B`.
- A nullable BPM/key/energy/vocal flag means **unknown**, never zero or false. Clients should render unknown values distinctly.
- No entity, EF navigation graph, owner key, access token or connection secret appears in public DTOs.
- Ownership comes exclusively from the authenticated issuer/subject pair, not a request body or user ID header. Every track, collection, profile and set query is scoped to that owner.
- Create responses use HTTP 201 and `Location`; successful deletes use 204 without an envelope.
- Successful JSON responses reuse Framework's envelope: `{ "succeeded": true, "data": ..., "error": null }`.
- Errors use `application/problem+json`, containing `type`, `title`, `status`, optional `detail`, `instance`, `code`, `traceId`, and validation `errors` keyed by field. OpenAPI exposes these as `ApiProblemResponse`.
- Empty-body status responses, including 401 authentication challenges, 403 authorization failures and unmatched-route 404s, also use problem JSON regardless of `Accept`. Their codes are `authentication_required`, `forbidden` and `not_found` respectively.
- Clients branch on status and `code`, not localized messages. Example codes: `validation_failed`, `duplicate_track`, `revision_conflict`, `resource_in_use`, `no_eligible_tracks`, `locked_track_unavailable`, `locked_position_unreachable`.
- New profile/collection writes use `expectedRevision: 0`; updates use the last fetched revision. Stale writes return 409. Clients re-fetch and offer reconciliation; do not silently overwrite.
- GET requests may be retried. The six POST operations for tracks, collections, CSV imports, Rekordbox imports, synchronous set generation and set-generation jobs accept an optional owner-scoped `Idempotency-Key` header for safe retries after an ambiguous network failure. Keys are 1-100 ASCII letters, digits, underscores or hyphens and expire after 24 hours. The same key, route and raw body replays the original status and JSON body with `Idempotent-Replayed: true`; a different route or body returns 422 `idempotency_key_reused`, and a pending request returns 409 `idempotency_in_progress`. Without a key, mutations retain their existing behavior. A crash between the business commit and marking a key completed can leave it pending until expiry. CSV and Rekordbox sequential re-imports skip normalized duplicates.

Pagination is one-based: `pageNumber=1&pageSize=20` with a maximum size of 100. Data contains `items`, `pageNumber`, `pageSize`, `totalCount`, and `totalPages`. Sorting always adds an ID tie-breaker. Pages can shift as the library changes; cursor paging for high-volume discovery is a later contract.

## Current endpoints

| Method | Route | Contract |
| --- | --- | --- |
| GET | `/api/v1/capabilities` | Available/planned features and limits |
| GET | `/api/v1/energy-curves/presets` | Five preset energy curves as editable control points |
| POST | `/api/v1/live/next` | Read-only ranked next tracks from the owner's library |
| POST | `/api/v1/set-generation-jobs` | Queue durable set generation; returns 202, a job body and `Location` |
| GET | `/api/v1/jobs` | Owner-scoped newest-first job page |
| GET | `/api/v1/insights/library/summary` | Read-only saved-set usage summary of the owner's library (see Library insights) |
| GET | `/api/v1/insights/library/tracks` | Paged per-track saved-set usage and status (see Library insights) |
| GET | `/api/v1/jobs/{id}` | Owner-scoped job status and result set ID |
| POST | `/api/v1/jobs/{id}/cancel` | Cancel queued job or request running-job cancellation |
| POST | `/api/v1/set-intents` | Preview validated set requirements from a natural-language prompt; no set is generated |
| GET/POST | `/api/v1/tracks` | Search/page or authorized metadata registration |
| GET/PUT/DELETE | `/api/v1/tracks/{id}` | Detail, revisioned correction or removal |
| POST | `/api/v1/imports/csv` | Bounded atomic metadata import |
| POST | `/api/v1/imports/rekordbox?authorizationConfirmed=true` | Raw Rekordbox collection XML, bounded atomic metadata import |
| GET/POST | `/api/v1/collections` | Page or create collections |
| GET/PUT/DELETE | `/api/v1/collections/{id}` | Ordered membership and revisioned edits |
| GET/PUT | `/api/v1/me/profile` | DJ preferences |
| GET | `/api/v1/sets` | Lightweight summaries, not full track lists |
| POST | `/api/v1/sets/generate` | Structured personal-library set generation |
| POST | `/api/v1/sets/journeys` | Preview three alternative drafts with health and overlap; nothing saved |
| POST | `/api/v1/sets/eligibility` | Read-only cumulative eligibility diagnostics for structured requirements |
| GET | `/api/v1/sets/{id}` | Latest set plan |
| DELETE | `/api/v1/sets/{id}?expectedRevision=N` | Revisioned removal of a set and its versions; clears its owner's job result links |
| GET | `/api/v1/sets/{id}/export?format=m3u8\|rekordbox&version=N` | Playlist file text from a saved version; approved version by default, otherwise latest |
| GET | `/api/v1/sets/{id}/positions/{position}/alternatives` | Ranked replacement suggestions for an unlocked position in the latest version |
| POST | `/api/v1/sets/{id}/explanation` | Evidence-based explanation through Framework AI services |
| PUT | `/api/v1/sets/{id}/tracks` | Full order, removals/replacements and locks |
| PUT | `/api/v1/sets/{id}/name` | Rename with `name` and `expectedRevision`; no new musical version |
| POST | `/api/v1/sets/{id}/regenerate` | New requirements, preserving locked positions |
| GET | `/api/v1/sets/{id}/versions` | Version metadata |
| GET | `/api/v1/sets/{id}/versions/{version}` | Historical snapshot |
| POST | `/api/v1/sets/{id}/versions/{version}/approve` | Approve an existing version with `expectedRevision` |
| GET | `/health/live`, `/health/ready` | Anonymous operational checks |

The detailed field definitions, validation limits and stable operation IDs are in `openapi.json`.

`POST /api/v1/set-intents` accepts a 1–1000 character nonblank `prompt` and a two-letter uppercase `territory`. It returns `requirements`, `assumptions`, `unresolved`, `provider` and `model` in the normal success envelope. The returned requirements always use planning mode, the request territory and an empty exclusion list. Clients should show the assumptions and unresolved terms for confirmation or editing, then submit the confirmed requirements to `/api/v1/set-generation-jobs` or `/api/v1/sets/generate`. The model sees only the prompt, the closed output schema, the five energy-curve values and up to 200 distinct genre and mood values from that owner's library. Unknown genres or moods are left unresolved; unsupported duration or BPM values are defaulted with an assumption. Invalid model output returns 422 `prompt_not_interpretable`; an unconfigured or disabled structured provider returns 503 `prompt_interpretation_unavailable`; provider transport failures and timeouts return 503 `ai_provider_unavailable` or `ai_provider_timeout`. Azure structured generation is available only when AI is enabled, `AI:Provider` is `Azure`, and `AI:Azure:Structured` supplies an HTTPS `Endpoint` and a `Deployment`. In Development, `ollama pull qwen3:4b` and `$env:AI__Provider = "Ollama"` enable structured interpretation against the configured `AI:Ollama` loopback endpoint root. Set explanations remain Local extractive. Local and Aws providers do not enable prompt interpretation.

Model-supplied interpretation assumptions describe missing or interpreted prompt values, with at most five entries of 160 characters each. Mapping assumptions about defaulted requirements are retained. The web builder uses this preview to fill editable requirements before generation.

Mood and vocals stay open unless explicitly requested in the original prompt. A model-proposed
mood is retained only when its matched library value appears as a whole word or phrase,
case-insensitively (`deep` matches `Deep`, `deeply` does not). A proposed vocal flag is retained
only when the prompt mentions `vocal`, `vocals`, `vocalist`, `instrumental`, `instrumentals`,
`acapella`, `a cappella`, `singing`, `singer`, `lyrics`, `no vocals` or `without vocals` as whole
words or phrases. Otherwise the field is null and a mapping assumption explains the removal.
Genre, BPM, duration and energy-curve mapping are unchanged.

## Set names and renaming

Capability `setNaming` enables optional nullable `name` on synchronous generation and generation
jobs. Missing, null, empty or whitespace-only names request automatic naming. Explicit names
retain their existing raw-input maximum of 150 characters and are stored trimmed. Existing sets
are never renamed automatically; idempotent generation replays return the original set and name.

Automatic names use `[Mood ]Style - Shape - N min`, without a date. Duration is the requested
seconds divided by 60, rounded down to whole minutes. Mood appears only when requested. Style
is a nonblank subgenre shared by at least half of the selected tracks, otherwise the requested
genre, otherwise a genre shared by at least half, otherwise `Mixed`. Groups ignore case;
qualifying groups sort by track count descending, then case-insensitive ordinal name ascending.
Each group uses its ordinal-smallest spelling, independent of track order. Missing metadata
counts in the denominator. Subgenre naming adds no subgenre filter to generation.

Shape is the saved energy profile's name for synchronous profile generation, `Custom journey`
for explicit energy points, or the preset label: `Progressive build`, `Wave`, `Peak & cooldown`,
`High energy`, `Warm-up`. Jobs store resolved profile points, so their profile shape is
`Custom journey`. Prompt jobs use interpreted requirements and selected tracks, never prompt
text as the name. No naming provider or network request is used.

Parts are trimmed and control characters removed. Style and shape are shortened to fit 150
characters including any suffix. If the caller already has that exact name, try ` (2)`, ` (3)`
and so on, fitting each candidate separately. Comparisons for existing set names are ordinal
and case-sensitive. Other owners' names are never considered. Names are not unique: concurrent
generations may share a name. Unusable naming metadata cannot prevent generation; the generic
fallback is `MixPilot set - N min`.

`PUT /api/v1/sets/{id}/name` accepts `{ "name": "New name", "expectedRevision": 3 }`.
Name is required, contains 1-150 characters after trimming, and contains no control characters
(including at its edges). Names may duplicate another set. Success returns 200 with
`CommonResult<SetResponse>` for the latest version, the trimmed name and incremented `revision`.
The response `updatedAt` is the version's creation time and stays unchanged; the set list
(`GET /api/v1/sets`) `updatedAt` reflects the rename. Invalid input returns 400 `validation_failed`,
an unknown or another owner's set returns 404 `not_found`, and a stale revision returns 409 `revision_conflict`.
The endpoint accepts no idempotency key; repeating the old revision returns 409.

Revision is the concurrency token for all set mutations. Version numbers represent musical
history: rename creates no version and changes no tracks, order, locks, energy targets, health,
plan JSON, version origin, approval or version timestamps. Future historical track-usage
calculations therefore see the same musical history. Edit, regeneration, approval and journey
variant saves never rewrite an existing name. Export file names use the current set name.

## Custom energy curves

Capability `customEnergyCurves` enables optional `energyTargets` on structured set requirements:

```json
"energyTargets": [{ "at": 0, "energy": 4 }, { "at": 0.5, "energy": 9 }, { "at": 1, "energy": 4 }]
```

Supply 2–12 points, with strictly increasing `at` values, starting at 0 and ending at 1.
Energy is 1–10 inclusive; both values accept at most two decimal places and are stored as
sent. Invalid points, null entries or an empty array return 400 `validation_failed`.
Omitting the field or sending null uses the existing preset formula. When points are present,
`energyCurve` retains its existing contract and identifies the preset the journey was based on;
the points determine the targets. Targets interpolate linearly between points, with elapsed
progress clamped to 0–1. Generation, alternative ranking and health share this calculation.
Health's energy explanation reads "Follows custom journey".

The field works in synchronous generation, journey previews, regeneration and structured
generation jobs. Eligibility validates it but ignores it when filtering tracks. Set responses
return the saved points. Versions store them in existing plan JSON, and jobs in existing
requirements JSON; no migration is needed. Older stored plans without the field keep their
preset behavior. Live next-track recommendations remain independent of set curves.

`GET /api/v1/energy-curves/presets` returns the normal success envelope with an array of
`{ curve, label, exact, points }`, identical for every authenticated owner:

| curve | label | exact | points `(at, energy)` |
| --- | --- | --- | --- |
| `gradualBuild` | Progressive build | true | (0,3), (1,9) |
| `wave` | Wave | false | 12 samples, with positions and energy rounded to two decimals |
| `peakAndCooldown` | Peak & cooldown | true | (0,3), (0.7,9), (1,4) |
| `highEnergy` | High energy | true | (0,8.5), (1,8.5) |
| `warmUp` | Warm-up | true | (0,2), (1,5) |

Wave positions are `round(i / 11, 2)` for i=0…11; energy is sampled at each published
position and rounded to two decimals. Editing these points produces a piecewise linear
approximation, rather than the original sine formula. The other four presets are exact.

## Alternative set journeys

`POST /api/v1/sets/journeys` accepts `SetRequirementsRequest` directly, with the same validation,
owner-scoped 5,000-track library limit, rights and musical eligibility as synchronous generation.
It returns `CommonResult<SetJourneysResponse>` with `drafts` in this order:

| Variant | Label | Generation rule |
| --- | --- | --- |
| `best` | Best match | Existing deterministic greedy ranking, unchanged |
| `opening` | Different opening | Forbid the best draft's first track at the unlocked opening position; it remains eligible later |
| `path` | Different path | Subtract **0.15** from the ranking value of every track used in best; those tracks remain eligible |

Each draft contains `variant`, `label`, a factual one-line `description`, `tracks` (the same
metadata, rights, scores and reasons as a saved set's tracks), `durationSeconds`, generation
`warnings`, nullable `healthScore` and `healthGrade`, `subScores` (the same shape and formula
as set health), `overlapWithBest` and `notes`. Health describes metadata planning, not audio
analysis. Existing generation warnings, including missing key metadata and underfill, are retained.

Overlap is the shared track count divided by the larger draft's track count, rounded to two
decimals (midpoints to even); best has overlap 1. Alternative drafts with unrounded overlap
above 0.6 include `Shares {p}% of its tracks with Best match (small library)`, with the percentage
rounded to a whole number. A health score more than 10 points below best adds
`Scores {d} points below Best match`. An ordered track-ID list equal to an earlier draft adds
`Same as {label}`, naming the first such draft. All three drafts are returned even when equal;
clients may hide duplicates. If no different opener fits the duration budget, opening equals
best and reports that fact. A small library never fails merely because it cannot offer variety.
When best itself cannot be generated, this endpoint returns the same 422 `no_eligible_tracks`
and diagnostic detail as synchronous generation.

`POST /api/v1/sets/generate` accepts optional `variant`: `null` or `best` preserves existing
generation; `opening` and `path` use the corresponding preview rule. Values are case-sensitive;
other strings, including the empty string, return 400 `validation_failed`. Ties still use track
ID, and penalties affect ranking only, not the reported transition compatibility.
Generation is deterministic for the same requirements, library metadata and rights eligibility.
Saving follows the current library at save time: it reproduces the preview order when those
inputs are unchanged; edits, deletions, rights expiry or changed requirements can change it.
Only saving persists a set. Preview requires no name, writes nothing and accepts no idempotency
key. Capabilities advertise `setJourneys`. Set-generation jobs retain their existing request
and persisted requirements meaning, with no variant option; save a chosen preview through the
synchronous generation endpoint. Regeneration and locked-position behavior are unchanged.

## Set eligibility and deletion

`POST /api/v1/sets/eligibility` accepts `SetRequirementsRequest` directly and returns
`CommonResult<SetEligibilityResponse>` without changing any data. The data contains
`libraryCount`, `steps`, `eligibleCount` and nullable `blockingFilter`. Each step has `filter`,
`description` and `remainingCount`, applying its condition to the preceding remainder:
`metadata` (known BPM, energy 1–10, positive duration), `rights` (mode, territory and license
window), `bpm`, then optional `genre`, `mood`, `vocals` and `exclusions`. Unset optional filters
are omitted. `blockingFilter` names the first step that leaves zero tracks; it is null if
tracks remain. Counts use only the authenticated owner's library, with the standard 5,000-track
limit, and the final count equals the engine's eligibility predicate. Duration-budget fitting
happens during planning and is not an eligibility filter.

Synchronous generation and regeneration errors with code `no_eligible_tracks` name the blocking
step and its preceding count, for example `0 tracks left after Mood 'Deep' (20 before)`.
If eligible tracks cannot fit the duration budget, the error describes that separately.
Jobs continue to store only the error code; clients can submit the job's requirements to the
eligibility endpoint for current diagnostics. These counts reflect the current library and time.

`DELETE /api/v1/sets/{id}?expectedRevision=N` returns 204 with no body, 404 `not_found` for
unknown or other owners' sets, or 409 `revision_conflict` for a stale revision. It removes all
saved versions through the existing cascade and clears `resultSetId` on that owner's linked
generation jobs in the same transaction. Tracks and job history are retained. Capabilities
advertise `setEligibility` and `setDeletion`. Neither endpoint accepts an idempotency key.

## Track metadata and CSV import

Track responses always include `album`, `label`, `releaseDate`, `subgenre` and `tags`.
Text defaults to `""`, tags to `[]`, and an unknown release date to `null`. Album and label
accept up to 200 characters; subgenre accepts up to 100. Dates use `yyyy-MM-dd`, from
1900-01-01 through today's UTC date plus one year.

On create, omitted or null metadata uses these defaults. On update, omitted or null metadata
keeps its current value, so existing clients preserve it. Send `""` to clear a text field,
`[]` to clear tags, or `clearReleaseDate: true` to clear the date. Supplying a non-null
`releaseDate` together with `clearReleaseDate: true` is a validation error.

Tags are trimmed, internal whitespace is collapsed, and empty entries are dropped. Duplicates
are removed case-insensitively, preserving order and the first spelling. At most 20 distinct
tags remain after normalization; each is at most 40 characters and cannot contain `|`.

`GET /api/v1/tracks` also searches album and label through `search`. Optional `subgenre` and
`tag` filters match exactly, case-insensitively; `tag` normalizes whitespace and matches a
whole tag, so `house` does not match `deep house`. Use `sortBy=releaseDate` with either
`direction=asc` or `direction=desc`; undated tracks sort last, followed by the ID tie-breaker.
Use `missing=energy`, `missing=bpm` or `missing=key` to list tracks lacking that value, combined with the other filters, sorting and paging; `missing=energy` finds tracks that need energy before set planning.

CSV requires `artist,title,durationSeconds`. Optional columns are `version,bpm,musicalKey,energy,
genre,mood,hasVocals,album,label,releaseDate,subgenre,tags`. Release dates must be full invariant
`yyyy-MM-dd` dates; CSV tags are separated by `;`. The same metadata validation applies to
API writes and CSV imports. Invalid metadata reports `CSV record N: …`, and the whole import
is rejected before any track is saved. Existing CSVs without the new columns keep working.

## Rekordbox collection XML import

Export the collection from Rekordbox with **File > Export Collection in xml format**. Send the
file bytes directly to `POST /api/v1/imports/rekordbox?authorizationConfirmed=true` with
`Content-Type: application/xml` (also accepts `text/xml`). Do not send multipart or a JSON string.
Missing or false authorization confirmation returns 422 `authorization_required`, including on
idempotent replays. The declaration grants reference/planning only.

This action alone permits a body up to **16 MiB (16,777,216 bytes)**; other endpoints retain
the global **1 MiB** limit. Oversized bodies return 413 `application/problem+json` with code
`request_too_large`. An import accepts at most 5,000 direct `TRACK` elements in
`DJ_PLAYLISTS/COLLECTION`, counting invalid entries and duplicates toward that limit. DTDs and
entities are prohibited. Malformed XML, a missing root/collection or too many tracks returns
400 `rekordbox_invalid` with a short message that does not disclose XML content. Track children
such as `TEMPO` and `POSITION_MARK`, and all `PLAYLISTS`, are ignored.

| Rekordbox attribute | MixPilot field and mapping |
| --- | --- |
| `Name`, `Artist`, `Mix` | Trimmed title (required, max 300), artist (required, max 200), version (max 200) |
| `TotalTime` | Required integer duration in seconds, 1–7200 |
| `AverageBpm` | Invariant decimal BPM, 20–300 inclusive; otherwise unknown (`null`) |
| `Genre`, `Album`, `Label` | Trimmed genre (max 100), album and label (max 200 each) |
| `Tonality` | Camelot key, converted as below; unrecognized values are unknown |
| `Comments` | Mixed In Key `Energy N`, case-insensitive, 1–10; optional `:` or `-` before the number; otherwise unknown |
| `Location` | Trimmed `sourceUrl`, up to 2048 characters, otherwise unknown; stored without URI decoding or file access |
| `Year` | Ignored: MixPilot requires full release dates, never a guessed month/day |

Key conversion accepts Camelot `1A`–`12B` case-insensitively; classic minor suffixes `m`, `min`
and `minor`; and Open Key `1m`–`12m` / `1d`–`12d`. The classic wheel is:

| Camelot number | Minor (A) | Major (B) |
| --- | --- | --- |
| 1 | Abm / G#m | B |
| 2 | Ebm / D#m | F# / Gb |
| 3 | Bbm / A#m | Db / C# |
| 4 | Fm | Ab / G# |
| 5 | Cm | Eb / D# |
| 6 | Gm | Bb / A# |
| 7 | Dm | F |
| 8 | Am | C |
| 9 | Em | G |
| 10 | Bm | D |
| 11 | F#m / Gbm | A |
| 12 | Dbm / C#m | E |

For Open Key number `n`, the Camelot number is `((n + 6) % 12) + 1`; `m` maps to A and `d`
to B (for example `1m = 8A`, `6d = 1B`, `12m = 7A`). Energy is read only from the MIK
comment convention: `8A - Energy 6`, `Energy 10` and `energy:3` are examples. `Energy 11`,
ratings and colors do not supply energy. Mood, subgenre, tags and vocals remain unset.

Rows missing title/artist/valid duration or exceeding text limits are skipped and counted.
Duplicates use normalized artist/title/version against this owner's library and earlier valid
rows in the same file; existing tracks are never changed. Valid new tracks are `myLibrary`
with a current authorization declaration and `canReference: true`; no media permissions are
granted. If the existing library plus all new tracks would exceed 5,000, the import returns
422 `library_limit` and saves nothing. Parsing and validation finish before one atomic write.

The success envelope contains `createdCount`, `skippedDuplicateCount`, `skippedInvalidCount`,
`missingBpmCount`, `missingKeyCount`, `missingEnergyCount` and `createdTrackIds`. Missing counts
refer only to created tracks. The synthetic `samples/rekordbox-sample.xml` creates 10 tracks,
skips one duplicate and one invalid row, and reports missing counts 3/1/4 (BPM/key/energy).
An unkeyed re-import creates zero and skips 11 duplicates plus the invalid row; a byte-identical
request with the original idempotency key replays the original response. Capabilities include
`rekordboxImport`. Serato, playlist-to-collection import and synchronization remain future work.

## DJ software playlist export

`GET /api/v1/sets/{id}/export?format=m3u8` or `?format=rekordbox` returns a playlist from the
owner's saved set snapshot. `format` is required; unsupported or missing values return 400
`validation_failed`. Optional `version` must be an integer >= 1. With no version, export uses
the set's **approved version**, or the latest version if none is approved. An unknown version,
missing set or another owner's set returns 404 `not_found`. Export changes no revision,
version or approval and uses saved metadata even if the live library has changed.

The response is JSON in the usual `CommonResult<SetExportResponse>` envelope, with `setId`,
`version`, `format`, `fileName`, `mediaType`, `content`, `includedCount` and `skippedTracks`.
Clients create a download from the UTF-8 `content` using `fileName` and `mediaType`; the API
does not return a file body. File names replace unsafe filename/control characters with `_`,
collapse whitespace and limit the set-name portion to 100 characters (empty: `MixPilot set`).

Only tracks with local absolute `file://localhost/...` or `file:///...` locations are included,
in snapshot position order. Locations from other hosts/schemes, malformed escapes and paths
containing control characters are skipped. Each skipped entry contains its original `position`,
`trackId`, `artist` and `title`. If every track is skipped, the response is 422
`export_no_file_locations`: "None of this set's tracks has a file location. Import your library
from Rekordbox to export playlists."

- **M3U8:** `audio/x-mpegurl`, `<safe set name> v<version>.m3u8`. LF-delimited `#EXTM3U`, then
  `#EXTINF:<durationSeconds>,<artist> - <title>` and a decoded local path for each track. CR/LF
  are removed from artist/title. Percent escapes are decoded once. `/C:/Music/...` becomes
  `C:\Music\...`; other paths remain POSIX (for example `/Users/dj/Music/...`), regardless of
  the API server's operating system. Encode literal `#` and `?` in file paths as `%23` and `%3F`;
  URI query strings and fragments are not part of a path.
- **Rekordbox XML:** `application/xml`, `<safe set name> v<version>.xml`. A `DJ_PLAYLISTS`
  document with MixPilot product metadata, a collection with sequential track IDs and one
  playlist named `<set name> v<version>` in the same order. Original file URIs are preserved;
  title/artist/mix/genre/duration and known BPM are exported with XML escaping. Camelot keys
  (`Tonality`), cue points and audio are omitted.

In Rekordbox, enable **Preferences > View > Layout > rekordbox xml**, select the downloaded
XML file in the rekordbox XML configuration, then open the **rekordbox xml** tree to import
the playlist. The audio files must exist at those locations on the DJ's computer. Export only
references metadata; the server never checks or opens the audio files. Frontend download UI,
Serato crates and Traktor NML are deferred.

## Rights and availability

Initial registrations are `myLibrary` with availability `registeredMetadata`. This does not claim that an audio file is uploaded, playable, downloadable or verified. The authorization declaration enables reference/planning only. Audio permissions default false and cannot be supplied through track-write requests. Metadata imports never download media.

Planning filters by `CanReference`, dates and territories. Mixable additionally requires `CanMix`; initial metadata-only registrations therefore do not qualify. `Mixable` is an eligibility filter, not a mixing endpoint. Playlist export references metadata only; audio rendering/export/publishing require separate checks and implementations later.

Saved versions contain metadata and rights snapshots for historical explanation. They are **not** current permission grants. Regeneration and manual edits re-read current tracks and validate current rights. Every future media operation must check live rights rather than trusting a saved response.

Approval rechecks every track's current eligibility and rights against the selected version's requirements. A failure returns 422 `track_ineligible` without changing the set. A successful approval increments the set revision and sets `approvedVersion`; repeating approval of that version at the current revision changes nothing. New edit/regeneration versions remain `draft` while the approved version stays `approved`. When another version is approved, the earlier approval becomes `superseded`. `SetResponse` includes `status` and `approvedVersion`; version metadata includes `status` and `approvedAt`.

Set version numbers are contiguous within a set and are independent of its `revision`. `approvedAt` records when a version was first approved; later supersession does not change it.

Every set detail response and versions-list entry includes `origin`, stored with that immutable
version's plan. **Provenance records selection, not playback.** It does not confirm that a
track was played or drive personalization. `origin.kind` is:

- `generated` for synchronous or job generation without a variant;
- `journey` with `variant: "best" | "opening" | "path"` for generation with an explicit variant
  (including explicit `"best"`);
- `regenerated` for saved regeneration;
- `manual-edit` for edits without a hint or with a `manual-edit` hint;
- `suggestion-accepted` for an edit labelled by the client as accepting a suggestion;
- `unknown` for older stored versions without provenance.

`PUT /api/v1/sets/{id}/tracks` accepts optional
`origin: { kind: "manual-edit" | "suggestion-accepted", position?, predictedHealth? }`.
`suggestion-accepted` requires a 1-based `position` within the **new** track order. Optional
integer `predictedHealth` must be 0–100. Invalid kinds, missing/out-of-range suggestion
positions or out-of-range predictions return 400 `validation_failed`, saving nothing.
Suggestion origins expose `position`, the supplied `predictedHealth` (null if absent), and
`actualHealth`, computed server-side from the saved snapshots using the same evaluation as
`GET /api/v1/sets/{id}/health`. The hint is only a client-supplied selection label; it does not
prove a suggestion was requested or change tracks, locks, eligibility or revision rules.
Manual-edit hints discard position/prediction details; other origins have null detail fields.
The web app's suggestion hint integration is a separate task.

`GET /api/v1/sets/{id}/positions/{position}/alternatives?limit=10` returns the latest version number, position, current track ID and up to `limit` candidates from the owner's current library (maximum 5,000 registered tracks). `limit` is 1–25, default 10; invalid values return 400 `validation_failed`. Missing or unowned sets and missing positions return 404 `not_found`; locked positions return 422 `position_locked`. When no candidate qualifies, `items` is empty (200).

Suggestions recheck current rights and musical constraints, exclude tracks already in the set, and reject longer swaps that exceed the 110% duration budget. Equal or shorter swaps are allowed even if the set is already over budget. Ranking combines transition compatibility with the existing neighbours (55%), the requested energy curve (30%) and duration similarity (15%), then track ID for ties. Scores and components are reported to three decimals, with BPM, key, energy and duration reasons. The endpoint is read-only and changes no revision or version. Apply a suggestion by replacing the track ID in the full ordered list sent to `PUT /api/v1/sets/{id}/tracks`, with the current `expectedRevision` and desired locks; that existing write revalidates eligibility. Capabilities advertise `setAlternatives`.

The alternatives response also includes nullable `current`, with the same track metadata,
score, components and reasons as an item. It scores the position's saved current track against
the same neighbours and energy target, with duration fit 1. This baseline remains available when
`items` is empty, so a client can compare improvements. It is null only when the current snapshot
cannot be scored (missing BPM, invalid/missing energy or non-positive duration); candidate ranking
is unchanged.

Both `items` and `current` include nullable integer `healthScore` and `healthDelta`.
`healthScore` predicts the latest version's overall set health with that candidate at the
requested position; `healthDelta` subtracts the stored latest version's health score and is
null if either score is unavailable. `current.healthScore` equals that stored baseline and
`current.healthDelta` is 0 when it has a score. These fields do not affect ranking or `score`.
Prediction uses the version's stored snapshots for the other tracks, retaining positions and
locks, and recomputes compatibility into the replacement and its next neighbour (rounded to
three decimals). Nothing is saved. Applying a suggestion re-reads all library metadata as
usual, so the predicted health matches the result when that metadata has not changed.

Camelot scoring uses circular number distance in mix order (earlier track to later track):
same key 1; same-letter neighbours or same-number relative keys 0.85; opposite-letter
neighbours 0.65; same-letter distance 2 (energy boost) 0.55; same-letter upward +7
(modulo 12) 0.5; same-letter distance 3 scores 0.3; other valid moves score 0.15;
unknown or invalid keys score 0. Only the +7 rule is directional: 8A to 3A scores 0.5,
while 3A to 8A scores 0.15. Key scoring retains its 30% weight within transition
compatibility. Generation and alternatives report "Compatible Camelot keys." for key
scores >= 0.8, "Workable Camelot key change." for scores >= 0.45 and < 0.8, and
"Key compatibility is limited or unknown." otherwise. Alternatives evaluate the previous
track to the candidate and the candidate to the next track. Saved set snapshots retain
their stored scores and reasons; this rule applies when calculating new scores.

## Reusable energy profiles

Capability `energyProfiles` exposes owner-scoped `/api/v1/energy-profiles`:

| Method and route | Request | Success |
| --- | --- | --- |
| `GET /api/v1/energy-profiles` | `pageNumber` (default 1), `pageSize` (default 20, 1–100) | Paged profiles, newest `createdAt` first, then `id` ascending |
| `GET /api/v1/energy-profiles/{id}` | — | Profile |
| `POST /api/v1/energy-profiles` | `{ name, points, expectedRevision: 0 }` | 201 + Location; revision 1 |
| `PUT /api/v1/energy-profiles/{id}` | `{ name, points, expectedRevision }` | Updated profile; revision incremented |
| `POST /api/v1/energy-profiles/{id}/duplicate` | `{ name }` | 201 + Location; new id and revision 1, copied points |
| `DELETE /api/v1/energy-profiles/{id}?expectedRevision=N` | Current revision | 204 |

Responses use the existing `CommonResult` / `PageResponse` envelopes. Each profile has
`id`, `name`, `points`, `revision`, `createdAt` and `updatedAt`. Create and duplicate accept
the optional owner-scoped `Idempotency-Key` header. PUT supplies the complete name and points;
resubmit the current value when changing only one of them.

Names are trimmed, required, 1–100 characters after trimming, and contain no control
characters. Names are unique per owner using `Trim().ToUpperInvariant()`, backed by the
database unique index. Create, update and duplicate conflicts return 409
`energy_profile_name_conflict`; duplicate never renames automatically. A case-only rename
of the same profile is allowed, and different owners can use the same name. Invalid names
or points return 400 `validation_failed`. Points use exactly the existing `energyTargets`
validation and messages: 2–12 points, strictly increasing positions from 0 to 1, energy
1–10 and at most two decimals. Create with a nonzero revision, stale update and stale delete
return 409 `revision_conflict`. Missing and foreign profiles return 404 `not_found`.

Structured requirements for generate, journeys, eligibility, regenerate and job creation
accept optional `energyProfileId`. Supplying both `energyProfileId` and `energyTargets`
returns 400 `validation_failed`; an unknown or foreign id returns 404 `not_found` at every
entry point. The service resolves the owner's profile at request time. Saved plans and queued
job `RequirementsJson` contain the resolved points and omit the profile id. The worker does
not look up profiles. Later edits or deletion cannot alter saved versions or queued jobs;
future requests resolve the latest profile points. Requests without an id retain their
existing preset or explicit-point behavior. There is no per-owner profile count limit.

The EnergyProfiles migration adds only its table, primary key, owner/creation index and unique
owner/normalized-name index. Applying it to a real database requires separate owner approval
as an R3 operation. Rolling it back drops all stored profiles; recovery after real use must
preserve profiles created since any pre-migration backup.

## Set health

`GET /api/v1/sets/{id}/health?version=N` returns `CommonResult<SetHealthResponse>`.
Omitting `version` selects the latest saved version, including when an earlier version is approved.
An explicit version must be an integer >= 1; an unknown version, set or another owner's set
returns 404 `not_found`. This read changes no revision, version or approval. It evaluates the
stored snapshot, so later library edits do not alter an earlier version's health.

The response contains `setId`, `version`, nullable integer `score` (0–100), nullable `grade`,
`weights: { harmonic: 35, energy: 30, bpm: 20, diversity: 15 }`, `subScores`, `transitions`, `tracks`
and coverage `warnings`. Sub-scores appear in harmonic, energy, bpm, diversity order, each
with `name`, nullable integer `score`, original `weight` and human-readable `explanation`.
This is a **planning score from metadata, not audio analysis**; coverage notes must accompany it.

Tracks are evaluated in snapshot `position` order. Each sub-score is rounded to an integer
(midpoints to even), then the overall score is rounded the same way from
`sum(available score * weight) / sum(available weights)`. An unavailable sub-score has
`score: null` and an explanation of the missing input; its weight is redistributed
proportionally. An empty set has no available scores, so overall and grade are null.
A single track has no harmonic or BPM score, but energy and diversity remain available.

| Sub-score | Formula before rounding |
| --- | --- |
| harmonic | 100 × mean graded Camelot score above, over transitions with two valid keys |
| energy | 100 × mean `1 - abs(energy - target) / 9`, over tracks with energy 1–10; target uses custom points when supplied, otherwise the unchanged preset formula, at `clamp(elapsedBefore / requirements.durationSeconds, 0, 1)` |
| bpm | 100 × mean `max(0, 1 - abs(toBpm - fromBpm) / 16)`, over transitions with two valid BPMs (20–300) |
| diversity | `clamp(100 * distinctArtists / trackCount - 10 * adjacentSameArtistPairs, 0, 100)`; artists are trimmed and compared in invariant lowercase; collaborations are not split |

Energy progress includes the durations of all earlier tracks, including those with unknown
energy. `tracks` contains one entry per snapshot in position order: `position`, `trackId`,
`energy` (null for unknown or values outside 1–10), and `targetEnergy` rounded to two decimals
(midpoints to even). Targets come from the same progress and curve calculation used by the
energy sub-score, which retains full precision. Energy explanation labels match the builder:
"Progressive build", "Wave", "Peak & cooldown", "High energy", and "Warm-up"; custom points use "custom journey".
Grade is `excellent` for score >= 85, `good` >= 70, `fair` >= 55, otherwise `needsWork`.
Artist repetition explanations use the first spelling of the most repeated artist; ties and
largest-gap ties use the earliest occurrence in position order.

Each transition describes the later track's `position`, `fromTrackId`, `toTrackId`, nullable
`fromKey`/`toKey`, nullable `harmonic` (0–1), the shared `keyReason`, signed nullable `bpmDelta`
(to minus from), nullable `bpm` factor, signed nullable `energyDelta`, and `transition` (the
later track's **stored compatibility**, which is not recomputed). `flags` is an ordered subset
of `keyClash` (valid harmonic < 0.45), `bpmJump` (absolute delta > 6), `energyDrop` (delta <= −3),
`unknownMetadata` (missing/invalid key, BPM or energy on either side). Unknown keys produce
null harmonic and the shared limited/unknown reason, without a `keyClash` flag.
Warnings report excluded track counts and the usable transition or track coverage.
Capabilities advertise `setHealth`.

## Live next-track recommendations

`POST /api/v1/live/next` ranks the next track from the authenticated owner's current library
(up to 5,000 tracks). Capability: `liveNextTrack`. It reads metadata only, saves no play history
or sets, changes no revisions and needs no idempotency key.

```json
{
  "currentTrackId": "00000001-0000-0000-0000-000000000000",
  "territory": "HU",
  "playedTrackIds": [],
  "energyDirection": "hold",
  "bpmWindow": 6,
  "limit": 5
}
```

`currentTrackId` must be a nonempty GUID and `territory` is required, two uppercase letters.
`playedTrackIds` defaults to empty (maximum 500 IDs); `energyDirection` is `up`, `hold` (default)
or `down`; `bpmWindow` is 0–20 (default 6); optional `genre` is at most 100 characters and uses
exact case-insensitive matching; `limit` is 1–10 (default 5). Invalid inputs return 400
`validation_failed`; an unknown or another owner's current track returns 404 `not_found`.

Candidates must meet generation's Planning eligibility: known BPM, energy 1–10, positive
duration, current reference rights, license dates and territory, optional genre, and BPM within
the inclusive current BPM ± window. Unknown current BPM removes the window (0–1000).
There is no mood, vocal or duration-budget filter. The current track and all played IDs are
excluded; another owner's tracks are never considered. The current track may have unknown
metadata; candidates still require generation's metadata and rights.

For `hold`, unknown current energy, or a direction fallback, ranking uses
`0.7 × Compatibility(current, candidate) + 0.3 × energyFit`, with the unchanged
40% BPM / 30% graded Camelot / 20% energy / 10% genre compatibility. Energy fit is
`1 − abs(candidate.energy − target) / 9`, where target is current energy +1 for `up`, unchanged
for `hold`, or −1 for `down`, clamped to 1–10. Unknown current energy gives every candidate
energy fit 1.

For `up`/`down` with known current energy, first restrict eligible candidates to strictly
higher/lower energy. If any exist, rank only those by `0.7 × T' + 0.3 × energyFit`, where
`T' = (0.4 × bpm + 0.3 × harmonic + 0.1 × genre) / 0.8` uses the same BPM, graded Camelot
and genre factors as compatibility, excluding energy similarity. If none exist, use the
original ranking over all eligible candidates and set `directionFallback: true`, including
when no eligible candidates exist. Otherwise `directionFallback` is false; it is always false
for `hold` or unknown current energy. Eligibility, rights and exclusions apply before this
direction test. Sort by full-precision score descending, then track ID; report score and
transition compatibility rounded to three decimals. `transition` always reports the full
compatibility including energy similarity, even when ranking uses `T'`.

The `CommonResult<LiveNextResponse>` data contains `currentTrackId`, `energyDirection`,
`eligibleCount` (all eligible candidates before direction filtering or limiting), `items`,
and `directionFallback`. Each item contains `trackId`, `artist`, `title`,
`version`, `durationSeconds`, `bpm`, `musicalKey`, `energy`, `genre`, `score`, `transition`,
`keyReason` and ordered `reasons`: signed `BPM +1.25`, `BPM -1.25` or `BPM ±0` (or
`BPM unknown`), the shared key reason, then `Energy 5 → 6` (or `Energy unknown`). Numeric
reasons use invariant decimal formatting. No candidates returns 200 with `items: []` and
`eligibleCount: 0`. This beta recommendation is a metadata planning aid; playback, DJ-software
integration and persisted play history are separate work.

## Library insights

Capability `libraryInsights` advertises two read-only, owner-scoped endpoints that summarize how the library is used by
**saved sets**. Appearing in a saved set is planned usage; it is never evidence that a track was played, and every response
carries `basis: "savedSets"`. No performance history exists in MixPilot yet.

- `GET /api/v1/insights/library/summary` returns `CommonResult<LibraryInsightsSummaryResponse>`.
- `GET /api/v1/insights/library/tracks` returns `CommonResult<LibraryInsightTracksResponse>` with a `PageResponse` of tracks.

Shared query parameters: `from` and `to` (ISO 8601 UTC instants with `Z` or an explicit offset; an offset-less value is 400),
`scope` (`eligible` default, or `approved`: only sets with an approved version), `forgottenDays` (7-730, default 90) and
`recentImportDays` (1-365, default 30). The summary adds `top` (1-25, default 5). The tracks endpoint adds `pageNumber`,
`pageSize` (1-100), `status` (`all`, `neverUsed`, `recentlyImportedNeverUsed`, `olderNeverUsed`, `forgotten`, `active`, `used`),
`sortBy` (`importedAt`, `allTimeSavedSetCount`, `selectedPeriodSavedSetCount`, `lastSavedSetAt`, `artist`, `title`) and
`direction`. Without `sortBy` the order is newest import first. Explicit sorts default to ascending for `artist`, `title` and
`lastSavedSetAt` and to descending for `importedAt` and the counts. Ties always break on artist, title and track id, ordinally.

**What counts.** Each saved set counts once, through its *counted version*: the approved version when one exists (even if newer
drafts exist), otherwise the latest version. Other versions are never read. The counted date is that version's creation time. A
set's name and revision never affect usage, regeneration of an unapproved set replaces its counted version, and deleted sets
leave no trace. Unsaved alternatives, previews and failed or cancelled jobs are not saved sets.

**Period.** `from` is inclusive and `to` exclusive, in UTC. With neither parameter no period is selected and the
`selectedPeriod` blocks are `null`. A future `from`, `from >= to` or a span over 3,650 days is 400. A future `to` is accepted.
`asOf` is the time of calculation; it is not a reconstruction of the database at that instant.

**Classification is always all-time** within the chosen scope, and the period never changes it. A track in no counted set is
`neverUsed` (split into recently imported when imported within `recentImportDays` of `asOf`, inclusive, and older). A track last
saved strictly before `asOf - forgottenDays` is `forgotten`; the rest are `active`. `allTime` and `selectedPeriod` counts are
reported separately.

**Rankings.** `topArtists`, `topGenres` and `topSubgenres` use the current library metadata. Values are compared after trimming,
collapsing whitespace and invariant upper-casing; the most frequent original spelling is shown. Blank values appear under
`unspecified`, not in the ranked items. Each value reports `appearances` (track appearances across counted sets),
`distinctSets` and `distinctTracks`. The primary rank is `appearances`, then `distinctSets`, `distinctTracks` and the
normalized value, ordinally. `mostUsedTracks` needs at least two counted sets.

**Activity** counts persisted musical versions (never the revision number): sets created, musical versions created, versions
after the first, and first approvals. `ApprovedAt` records only the first approval of a version, so this is not an approval
event log, and deleted sets are not reconstructed.

**Integrity and provisional results.** `unresolvedTrackReferenceCount` is the number of distinct track ids in counted sets that no
longer resolve to a current library track. A counted plan that cannot be read is excluded and reported; it is never treated as an
empty set, and the request still returns 200. In that case `integrity.complete` is `false`, `unreadableCountedVersionCount`
and `unreadableReasons` (`invalidJson`, `missingTracks`, `invalidTrackId`, `missingCountedVersion`) say what happened,
`unreadableSetIds` lists up to 20 set ids (ascending, `unreadableSetIdsTruncated` says more exist), and `provisionalResults` names
the result groups that must not be treated as authoritative (usage counts, utilization, classification, most-used tracks,
metadata rankings and unresolved references on the summary; usage counts and classification on the tracks endpoint),
because tracks in unreadable plans were not counted and never-used or forgotten results may be overstated. `warningCodes`
carries stable codes (`unreadable_counted_plans`, `provisional_results`) so consumers need not parse `warnings` text.
No plan text or exception detail is returned. Consumers such as rediscovery must check `integrity.complete`.

**Consistency.** Sets are read in keyset batches of 100, one statement per batch. Each set is read atomically, but the whole
calculation is not a snapshot: a set changed during the request is counted as it was when its batch ran.

## Accounts

Every authenticated data endpoint needs an active account. The account owns all data; its opaque owner key is internal, is never returned and is independent of the identity provider's claims. `(issuer, subject)` only maps a login to its account.

- `POST /api/v1/me` creates the caller's account once and returns it on every later call (201 on creation, 200 afterwards; concurrent first calls create exactly one account). It requires a validated token whose provider-signed claims include exactly one non-blank `email` claim and exactly one `email_verified` claim whose value is a JSON boolean `true` or the string `true` in any letter case (no whitespace padding). The token handler flattens a JSON array into one claim per element: an array with ONE element, such as `[true]`, therefore reads as that element, while an array with several elements, duplicate claims, `false`, empty, `1`, `yes`, any other value and a missing claim are all refused with 403 `email_not_verified`. The trust boundary stays the signature, issuer and audience validation of the identity provider's token; nothing in the request body is trusted. It is the only authenticated endpoint usable before an account exists.
- `GET /api/v1/me` returns the current account: `accountId`, `status` (`active`, `suspended`, `pendingDeletion`, `deleted`), `plan` (`free` or `pro`), `emailVerified`, `limits` (`maxTracks`, `maxSavedSets`, `maxQueuedJobs`, `enforced`) and `createdAt`. The limits are static, provisional values that are not enforced yet (`enforced: false`).
- Any other authenticated endpoint called without an account returns 403 `account_not_bootstrapped`; a suspended, pending-deletion or deleted account receives 403 `account_suspended`, `account_pending_deletion` or `account_deleted` on every endpoint including `/me`.
- Only an active account's jobs are claimed: unclaimed (queued) jobs, and running jobs whose lease has expired. A job that is already running when its account is suspended is not interrupted and runs to completion; if its lease later expires it is not reclaimed while the account is not active and stays `running` (no cancellation or cleanup exists yet). A job whose owner has no account is never claimed.
- In Development with the Development identity (and in the test host) the account is provisioned automatically with the previous claims-derived owner key, so existing local data stays attached; hosted accounts always receive a random key. With the Development identity the first authenticated request provisions the account before the endpoint runs, so `POST /api/v1/me` answers 200 there, never 201. Deletion, export, quotas, billing and account linking are separate tasks.

## Authentication, caching and transport

Use an OIDC provider with client-appropriate authorization code + PKCE flows when the frontend is built. Web and native clients must request the same backend audience. Native tokens belong in secure platform storage. No secrets belong in client bundles. Authentication does not yet include an app-hosted account system.

The browser CORS allowlist is configurable; the Development default permits `http://localhost:5173` and `http://127.0.0.1:5173`. Mobile does not require browser CORS. API authorization applies equally to both. Use HTTPS for deployed clients.

TanStack Query keys should include the active identity and the resource/filter tuple. Clear identity-scoped caches at logout. On a successful mutation, refresh affected detail/list/set-version queries. `registeredMetadata` must not be rendered as a playable audio asset.

## Set-generation jobs and planned asynchronous contract

Set creation and a successful job finish commit in one database transaction. If the worker loses its lease before finish, that attempt's set is rolled back; a reclaimed attempt can generate one result. The synchronous generation endpoint is unchanged.

Set generation now has persistent jobs. `POST /api/v1/set-generation-jobs` accepts an optional name plus exactly one of structured `requirements` or `prompt` with `territory`. It returns 202 and a `Location` pointing to `/api/v1/jobs/{id}`. The job contains `kind: setGeneration`, status (`queued`, `running`, `succeeded`, `failed`, `cancelled`), progress, optional `errorCode` and `resultSetId`, timestamps and a correlation ID. `GET /api/v1/jobs` is offset-paged, newest first. The worker polls PostgreSQL, claims with a two-minute lease and retries an expired lease up to three attempts. Queued cancellation is immediate; running cancellation is honored between interpretation and generation steps. Terminal cancellation returns 409 `job_not_cancellable`. Jobs are enabled by default and can be disabled with `Jobs:Enabled=false`; `Jobs:PollSeconds` defaults to 2. The synchronous set-generation endpoint remains available.

Analysis/discovery and large imports remain planned for persistent jobs. SignalR will send owner-scoped job-change notifications carrying job ID and revision, prompting re-fetch. Clients must recover by polling after reconnects and missed events. Native push is a separate delivery mechanism.

No SignalR hub is implemented. CSV imports are synchronous and capped at 500 records/500,000 characters with a 1 MiB request limit. Rekordbox XML imports are synchronous and capped at 5,000 tracks/16 MiB on their action only.

## Rediscovery preference

Capability `rediscovery`. An optional `rediscovery` member of the set requirements, accepted wherever requirements are:
journeys, generate, regenerate and set-generation jobs. Absent or null means off, and output is then unchanged. It is ignored by
eligibility, alternatives, live next-track and prompt interpretation. It rests on saved-set usage only: a track in a saved set is
planned usage, never evidence that it was played.

```json
"rediscovery": { "categories": ["neverUsed", "forgotten", "underused"], "scope": "eligible", "forgottenDays": 90, "recentImportDays": 30 }
```

- `categories` (required, 1-4 different values): `neverUsed` (in no counted saved set), `recentlyImported` (never used and
  imported within `recentImportDays`), `forgotten` (used, not within `forgottenDays`), `underused` (not forgotten and in exactly
  one counted saved set).
- `scope`: `eligible` (default, every saved set) or `approved`. `forgottenDays` 7-730, `recentImportDays` 1-365.
- The counted version of a set is its approved version, otherwise the latest. Regeneration leaves the set being regenerated out.

A preferred track replaces the best candidate at a position only when its score is within 0.05 and it adds no key clash, BPM jump
above 6 or extra energy miss above one step that the best candidate would not. Hard constraints and locked positions are unchanged.
The whole draft is compared with its ordinary equivalent; the preference is dropped when Set Health would fall by more than 10
points. Each journey draft is judged on its own.

Sets and journey drafts that asked for it carry `rediscovery`: `status` (`applied`, `notApplied`), `reason`
(`unreadableHistory`, `noMatchingTracks`, `constraintsPreventIt`, `healthProtection`), `basis` (`savedSets`), `message`,
`matchingEligibleTracks`, `selectedTracks`, `healthScore`, `ordinaryHealthScore`. Chosen tracks carry their category in
`rediscovery` and one extra reason. All these members are omitted when not used.

Saving a generated set adds it to the history. A journey preview and the save that follows are calculated separately, so a new set
or a day boundary between them can change the result.
