# Runtime security gate (.NET 10) and the NU1903 warning

Status: facts verified on 2026-12-20 against the advisories published by GitHub, the dependency graph of `main` at
`e64b597` (Framework `138ab36`, AI-Framework `a4cd800`) and Release publishes of `MixPilot.Api`, framework-dependent and
self-contained. This is a local, single-user v0.1 release-candidate document (see [release scope](release-v0.1-scope.md));
it does not make the product production-ready or publicly deployable.

**This gate is a mandatory manual release-candidate check. CI does not run it and does not enforce it.** A green CI run says
nothing about the runtime that will run the API.

## What is at risk

| Advisory | CVE | Weakness | Severity | Affected | First patched |
| --- | --- | --- | --- | --- | --- |
| [GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) | CVE-2026-128145 | CWE-407, validating crafted JSON or CBOR input uses excessive CPU | High, CVSS 7.5 | .NET 10.0.0 to 10.0.15 (and 11.0.0) | 10.0.16 (11.0.1) |
| [GHSA-mr7c-36pq-2g89](https://github.com/advisories/GHSA-mr7c-36pq-2g89) | CVE-2026-136570 | CWE-770, unbounded caching of JSON property names exhausts memory | High, CVSS 7.5 | .NET 10.0.0 to 10.0.15 (and 11.0.0) | 10.0.16 (11.0.1) |

Both are denial-of-service flaws, reachable without authentication. The affected components are the `Microsoft.NETCore.App`
runtime and the standalone packages `System.Text.Json`, `System.Formats.Cbor` (first advisory only) and
`Microsoft.Bcl.Cryptography` (first advisory only).

**Deployment minimum: both shared frameworks, `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`, at 10.0.16 or later.**

## What this repository resolves

- **MixPilot targets net10.0.** `dotnet list MixPilot.sln package --vulnerable --include-transitive` reports no
  vulnerable package for any net10.0 project. No project resolves a `System.Text.Json` package for net10.0, because the
  shared framework supplies it. `Microsoft.Bcl.Cryptography` is pinned to 10.0.16 in `Directory.Packages.props`.
- **The warning comes from one project and one target.** `AIFramework.Azure` (AI-Framework) multi-targets net9.0 and
  net10.0: AI-Framework always targets net9.0 and adds net10.0 when the SDK is 10.0.100 or later. Its net9.0 asset graph
  resolves `System.Text.Json` 10.0.3 through `Azure.Core` 1.53.0, `System.ClientModel` 1.10.0 and `System.Memory.Data`
  10.0.3. Its net10.0 target resolves none. Because `MixPilot.sln` includes the AI-Framework projects, a solution restore
  audits that net9.0 graph and prints two NU1903 warnings, one per advisory id.
- **MixPilot does not consume the net9.0 asset.** A framework-dependent `dotnet publish` of `MixPilot.Api` (Release)
  contains no `System.Text.Json.dll` and no `System.Formats.Cbor.dll`, `MixPilot.Api.deps.json` lists no
  `System.Text.Json` package, and `Microsoft.Bcl.Cryptography.dll` is 10.0.16.

## What the warning means

- It is a real finding about a package version in a graph that MixPilot does not ship. It is not, by itself, proof that
  the running API is vulnerable, and a clean list is not proof that it is safe: **what protects the API is the runtime
  that runs it.**
- **Framework-dependent publish.** The app records only the minimum it needs: `MixPilot.Api.runtimeconfig.json` requires
  `Microsoft.NETCore.App` 10.0.0, so the host runs it on any installed 10.0.x, including a vulnerable 10.0.15. By the
  host's documented default (roll forward to the latest installed patch of the same line), installing 10.0.16 and
  restarting the API fixes the deployment. The host refuses to start (exit code 150, with a message listing the installed
  frameworks) only when a requirement cannot be met at all, so today nothing in the artifact itself rejects an unpatched
  runtime.
- **Self-contained publish.** It carries its own runtime. Updating the machine's runtime does not change it, and an SDK
  update does not update its package references; rebuild and redeploy it. A patched self-contained publish legitimately
  contains `System.Text.Json.dll` 10.0.16 (its assembly version stays 10.0.0.0, so the gate reads the product version,
  never the assembly version).
- The NU1903 warning is retained visibly. It is not suppressed, no `NuGetAudit` setting changes, and no project, props
  or workflow changes in this task. A normal restore still prints it.

## Running the gate

`scripts/Test-RuntimeGate.ps1` is read-only: it starts no MixPilot process, opens no database, restores and builds
nothing, and writes only to the console.

The runtime gate has been tested on Windows using Windows PowerShell 5.1. PowerShell 7, other operating systems, and inspection of elevated or other users' processes have not been validated.

Where the machine policy refuses unsigned scripts, run it with `-ExecutionPolicy Bypass`:

```powershell
# installed runtimes only
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-RuntimeGate.ps1

# plus a published folder
dotnet publish src\MixPilot.Api -c Release -o C:\temp\mixpilot-publish
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-RuntimeGate.ps1 -PublishPath C:\temp\mixpilot-publish

# plus a running .NET process
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-RuntimeGate.ps1 -ProcessId 1234
```

Exit code 0: every check passed. 1: at least one check failed (a line starting `FAIL` says which). 2: the script could
not run, for example a bad parameter or an unreadable configuration file. Anything that cannot be read is a failure,
never a pass. The RUNTIME checks always run and describe the machine; the PUBLISH lines describe the artifact.

| Check | Fails when |
| --- | --- |
| RUNTIME | the highest installed `Microsoft.NETCore.App` or `Microsoft.AspNetCore.App` 10.x is below 10.0.16 (a prerelease of 10.0.16 counts as below), or no 10.x runtime is installed, or `dotnet` is missing |
| PUBLISH, framework-dependent | a private copy of `System.Text.Json.dll`, `System.Formats.Cbor.dll` or `Microsoft.Bcl.Cryptography.dll` has a product version in the affected range or none that can be read (a patched private copy passes and is reported, because it overrides the shared framework's copy); a `*.deps.json` lists one of the three packages in the affected range; the runtime configuration lists no framework. The required framework version is reported, and the RUNTIME checks decide whether the host satisfies it |
| PUBLISH, self-contained | an embedded framework named in the runtime configuration is below 10.0.16; `System.Private.CoreLib.dll` (the embedded runtime) is missing, unreadable or in the affected range; any of the three assemblies is in the affected range or unreadable; a `*.deps.json` lists one of the three packages in the affected range. Patched bundled assemblies pass |
| PROCESS | the process does not exist, its `System.Private.CoreLib.dll` cannot be read, or its version is in the affected range |

Expected result on the development machine (2026-12-20): runtimes 10.0.16 for both frameworks; a framework-dependent
publish passes with `requires Microsoft.NETCore.App 10.0.0` and no `System.Text.Json.dll`; a self-contained publish passes
with `embeds Microsoft.NETCore.App 10.0.16` and an embedded `System.Private.CoreLib.dll` 10.0.16.

### Inspecting a running process (`-ProcessId`)

It reads the `System.Private.CoreLib.dll` that the process has loaded and checks its product version, which is the runtime
that process is actually using. It prints the path it read: for a framework-dependent app that is under the shared runtime
folder (for example `C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.16\`), for a self-contained app it is inside
the application folder. Limits:

- It uses `Get-Process` and the process's module list, so it is Windows-only and has been exercised on Windows PowerShell
  5.1 with a 64-bit process only. **Process inspection on Linux or macOS has not been tested** and is not claimed.
- It fails (it never passes) when the process does not exist or when its `System.Private.CoreLib.dll` cannot be read; the
  message then says `System.Private.CoreLib.dll is not readable (not a .NET process, or access denied)`. Exercised: a
  running 64-bit .NET 10 process (passes) and a process that is not .NET (fails). Not exercised: the process of another
  user, an elevated process and a 64-bit process read from a 32-bit shell, where the .NET documentation says reading the
  modules raises an error, which the script reports as the same failure.
- It inspects one process at one moment. A restart on a different runtime needs a new run.

## When the minimum changes

Edit the default of `-MinimumVersion` in the script and the table above in the same change, and re-verify the advisory
ranges. A new advisory that affects other packages needs the lists in the script extended.

## What this does not do

- **It is not enforced by CI.** The Backend checks workflow does not run it, and `actions/setup-dotnet` with `10.0.x`
  installs the newest 10.0 patch at run time, which is a fact about CI and not a check. The owner or reviewer runs the gate
  by hand before any release-candidate declaration, on the machine and the published artifact that will be used.
- **The artifact does not enforce a minimum runtime.** Nothing in the published `runtimeConfig` rejects an unpatched
  runtime. Requiring 10.0.16 in the build (for example with a build property) would change project or props files and is a
  separate owner decision, open until a release candidate is declared; this task does not make it.
- It cannot prove the state of another host: the installed runtime of the development machine says nothing about a
  different machine.
- It does not remove the net9.0 finding. Pinning `System.Text.Json` 10.0.16 or later for the net9.0 target of
  `AIFramework.Azure` is a change to AI-Framework that affects its other consumers; it needs its own cross-project task
  (proposed MP-SEC-004) and regression testing, and is not part of this gate.
- `release-v0.1-scope.md` was written before this gate existed and still describes it as planned; a separate documentation
  correction follows integration.
- It has been exercised on Windows PowerShell 5.1 only.
