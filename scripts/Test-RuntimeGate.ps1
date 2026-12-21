<#
.SYNOPSIS
  Read-only runtime security gate for MixPilot (task MP-SEC-003).

.DESCRIPTION
  Checks the facts behind GHSA-jhxf-6qff-p2jg (CVE-2026-128145) and GHSA-mr7c-36pq-2g89 (CVE-2026-136570):
  .NET 10.0.0 to 10.0.15 is affected, 10.0.16 is the first patched version. See docs/security-runtime-gate.md.

  It never changes anything: it starts no MixPilot process, opens no database, restores or builds nothing, and writes
  nothing except text on the console. Every check prints one line: PASS, FAIL or INFO.

  Checks
    RUNTIME  The highest installed Microsoft.NETCore.App and Microsoft.AspNetCore.App 10.x runtime is at least the minimum.
    PUBLISH  (with -PublishPath) The runtime configuration of a published folder, whether it is framework-dependent or
             self-contained, the standalone assemblies System.Text.Json, System.Formats.Cbor and Microsoft.Bcl.Cryptography,
             and the packages listed in the *.deps.json files.
    PROCESS  (with -ProcessId) The System.Private.CoreLib.dll a running process has loaded.

  Rules
    - Framework-dependent publish: the host runtime decides, so the RUNTIME checks apply; the runtime configuration is
      reported. A private copy of System.Text.Json.dll, System.Formats.Cbor.dll or Microsoft.Bcl.Cryptography.dll in the
      folder overrides the shared framework's copy and fails when its version is in the affected range; a patched private
      copy is reported and passes. A package in a *.deps.json fails on the same condition.
    - Self-contained publish: the folder carries its own runtime, so bundled copies of those assemblies are expected and
      must not be in the affected range, every embedded framework named in the runtime configuration must be at least the
      minimum, and the embedded System.Private.CoreLib.dll must be readable and not in the affected range.
    - The assembly version of runtime files is always 10.0.0.0 and proves nothing; only the product version is read.
    - Versions 10.0.0 to 10.0.15 and 11.0.0 are in the advisories' affected range. Other versions are not covered.
    - A path, file or version that cannot be read is a FAIL (fail closed), never a pass.
    - This is a manual check. CI does not run it, so it does not protect a deployment automatically.

  Exit codes
    0  every check passed
    1  at least one check failed
    2  the script could not run (bad parameter or unexpected error)

.PARAMETER PublishPath
  A folder produced by dotnet publish (optional).

.PARAMETER ProcessId
  The id of a running .NET process to inspect (optional, read-only).

.PARAMETER RuntimeListPath
  A text file with the output of dotnet --list-runtimes, used instead of running dotnet. For tests with a stubbed list.

.PARAMETER MinimumVersion
  The first patched 10.x version. Default 10.0.16.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-RuntimeGate.ps1

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-RuntimeGate.ps1 -PublishPath C:\temp\mixpilot-publish
#>
[CmdletBinding()]
param(
    [string]$PublishPath,
    [int]$ProcessId = 0,
    [string]$RuntimeListPath,
    [string]$MinimumVersion = '10.0.16'
)

$ErrorActionPreference = 'Stop'
$script:Failures = 0
$script:Checks = 0

function Write-Check([string]$Status, [string]$Id, [string]$Message) {
    if ($Status -ne 'INFO') { $script:Checks++ }
    if ($Status -eq 'FAIL') { $script:Failures++ }
    Write-Output ('{0,-4} {1,-8} {2}' -f $Status, $Id, $Message)
}

# Reads the leading major.minor.patch of a version text such as 10.0.16, 10.0.16+abc or 10.0.16-servicing.1.
# Returns $null when the text has no such prefix.
function ConvertTo-VersionInfo([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return $null }
    $m = [regex]::Match($Text.Trim(), '^(\d+)\.(\d+)\.(\d+)(?:[-+.](.*))?$')
    if (-not $m.Success) { return $null }
    return [pscustomobject]@{
        Version      = [version]('{0}.{1}.{2}' -f $m.Groups[1].Value, $m.Groups[2].Value, $m.Groups[3].Value)
        # a '-servicing' suffix marks a normal servicing build; any other '-' suffix (preview, rc, ...) is a prerelease
        IsPrerelease = ($Text.Trim() -match '^\d+\.\d+\.\d+-(?!servicing)')
        # the text without the '+commit' build metadata, for readable output
        Text         = ($Text.Trim() -replace '\+.*$', '')
    }
}

$minimum = ConvertTo-VersionInfo $MinimumVersion
if ($null -eq $minimum) { Write-Output "ERROR MinimumVersion '$MinimumVersion' is not a version such as 10.0.16"; exit 2 }
if ($minimum.Version.Major -ne 10) { Write-Output "ERROR MinimumVersion must be a 10.x version, got '$MinimumVersion'"; exit 2 }
$min11 = [version]'11.0.1'

# True when the version lies in the range the two advisories list as affected: 10.0.0 up to below the minimum, and 11.0.0.
function Test-Affected($Info) {
    $v = $Info.Version
    if ($v.Major -eq 10) {
        if ($v -lt $minimum.Version) { return $true }
        if ($v -eq $minimum.Version -and $Info.IsPrerelease) { return $true }
        return $false
    }
    if ($v.Major -eq 11) { return ($v -lt $min11) }
    return $false
}

# Only the product version is used: the file version of runtime files is a build number (10.0.1626.x for 10.0.16), not
# the release version. A missing or unreadable product version returns $null, which every caller treats as a FAIL.
function Get-ProductVersionText([string]$File) {
    $vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($File)
    if ($null -ne (ConvertTo-VersionInfo $vi.ProductVersion)) { return $vi.ProductVersion }
    return $null
}

try {
    # ---- RUNTIME -----------------------------------------------------------------------------------------------
    if ($RuntimeListPath) {
        if (-not (Test-Path -LiteralPath $RuntimeListPath -PathType Leaf)) { Write-Output "ERROR RuntimeListPath '$RuntimeListPath' is not a file"; exit 2 }
        $lines = @(Get-Content -LiteralPath $RuntimeListPath)
        $source = "runtime list file $RuntimeListPath"
    }
    else {
        $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
        if ($null -eq $dotnet) {
            Write-Check 'FAIL' 'RUNTIME' 'dotnet was not found on PATH, so the installed runtimes cannot be listed'
            $lines = @()
        }
        else {
            $lines = @(& $dotnet.Source --list-runtimes)
            if ($LASTEXITCODE -ne 0) { throw "dotnet --list-runtimes exited with $LASTEXITCODE" }
        }
        $source = 'dotnet --list-runtimes'
    }
    Write-Check 'INFO' 'RUNTIME' ("source: {0}; minimum secure version for 10.x: {1}" -f $source, $minimum.Text)

    $installed = @()
    foreach ($line in $lines) {
        $m = [regex]::Match([string]$line, '^\s*(Microsoft\.(?:NETCore|AspNetCore)\.App)\s+(\S+)\s+\[')
        if (-not $m.Success) { continue }
        $info = ConvertTo-VersionInfo $m.Groups[2].Value
        if ($null -ne $info) { $installed += [pscustomobject]@{ Name = $m.Groups[1].Value; Info = $info } }
    }
    foreach ($name in @('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')) {
        $tens = @($installed | Where-Object { $_.Name -eq $name -and $_.Info.Version.Major -eq 10 })
        if ($tens.Count -eq 0) {
            Write-Check 'FAIL' 'RUNTIME' "${name}: no 10.x runtime is installed"
            continue
        }
        # The host rolls a framework-dependent app forward to the highest installed patch of the same 10.0 line.
        $best = $tens | Sort-Object { $_.Info.Version }, { -[int]$_.Info.IsPrerelease } | Select-Object -Last 1
        if (Test-Affected $best.Info) {
            Write-Check 'FAIL' 'RUNTIME' ("{0}: highest installed 10.x is {1}, below the minimum {2} (GHSA-jhxf-6qff-p2jg, GHSA-mr7c-36pq-2g89)" -f $name, $best.Info.Text, $minimum.Text)
        }
        else {
            Write-Check 'PASS' 'RUNTIME' ("{0}: highest installed 10.x is {1}" -f $name, $best.Info.Text)
        }
        $lower = @($tens | Where-Object { Test-Affected $_.Info } | ForEach-Object { $_.Info.Text })
        if ($lower.Count -gt 0) { Write-Check 'INFO' 'RUNTIME' ("{0}: older, affected 10.x runtimes are also installed ({1}); remove them if no app needs them" -f $name, ($lower -join ', ')) }
    }

    # ---- PUBLISH -----------------------------------------------------------------------------------------------
    if ($PublishPath) {
        if (-not (Test-Path -LiteralPath $PublishPath -PathType Container)) {
            Write-Check 'FAIL' 'PUBLISH' "folder '$PublishPath' does not exist"
        }
        else {
            $root = (Resolve-Path -LiteralPath $PublishPath).Path
            $configs = @(Get-ChildItem -LiteralPath $root -Filter '*.runtimeconfig.json' -File)
            if ($configs.Count -eq 0) { Write-Check 'FAIL' 'PUBLISH' "no *.runtimeconfig.json in '$root': this is not a published .NET application folder" }
            $selfContained = $false
            foreach ($cfg in $configs) {
                $json = Get-Content -LiteralPath $cfg.FullName -Raw | ConvertFrom-Json
                $opts = $json.runtimeOptions
                if ($null -eq $opts) { Write-Check 'FAIL' 'PUBLISH' "$($cfg.Name): has no runtimeOptions"; continue }
                if ($null -ne $opts.includedFrameworks) {
                    $selfContained = $true
                    foreach ($fw in @($opts.includedFrameworks)) {
                        $info = ConvertTo-VersionInfo ([string]$fw.version)
                        if ($null -eq $info) { Write-Check 'FAIL' 'PUBLISH' "$($cfg.Name): included framework $($fw.name) has an unreadable version '$($fw.version)'" }
                        elseif (Test-Affected $info) { Write-Check 'FAIL' 'PUBLISH' "$($cfg.Name): self-contained, embeds $($fw.name) $($info.Text), which is in the affected range; rebuild with a patched SDK and redeploy" }
                        else { Write-Check 'PASS' 'PUBLISH' "$($cfg.Name): self-contained, embeds $($fw.name) $($info.Text)" }
                    }
                }
                elseif ($null -ne $opts.frameworks -or $null -ne $opts.framework) {
                    foreach ($fw in @($opts.frameworks) + @($opts.framework) | Where-Object { $null -ne $_ }) {
                        Write-Check 'INFO' 'PUBLISH' "$($cfg.Name): framework-dependent, requires $($fw.name) $($fw.version) or a later patch; the runtime on the host decides (see the RUNTIME checks)"
                    }
                }
                else { Write-Check 'FAIL' 'PUBLISH' "$($cfg.Name): lists neither frameworks nor includedFrameworks" }
            }

            # standalone assemblies named by GHSA-jhxf-6qff-p2jg
            foreach ($file in @('System.Text.Json.dll', 'System.Formats.Cbor.dll', 'Microsoft.Bcl.Cryptography.dll')) {
                $path = Join-Path $root $file
                if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
                    Write-Check 'PASS' 'PUBLISH' "$file is not in the folder"
                    continue
                }
                $text = Get-ProductVersionText $path
                $info = ConvertTo-VersionInfo $text
                if ($null -eq $info) { Write-Check 'FAIL' 'PUBLISH' "$file is present and its version cannot be read"; continue }
                if (Test-Affected $info) {
                    if ($selfContained) { Write-Check 'FAIL' 'PUBLISH' "$file $($info.Text) is in the affected range" }
                    else { Write-Check 'FAIL' 'PUBLISH' "$file $($info.Text) is a private copy in a framework-dependent publish, it overrides the shared framework's copy and is in the affected range" }
                }
                elseif ($selfContained) { Write-Check 'PASS' 'PUBLISH' "$file $($info.Text) is not in the affected range" }
                else { Write-Check 'PASS' 'PUBLISH' "$file $($info.Text) is a private copy that overrides the shared framework's copy; it is not in the affected range" }
            }

            # the embedded runtime of a self-contained publish
            if ($selfContained) {
                $corePath = Join-Path $root 'System.Private.CoreLib.dll'
                if (-not (Test-Path -LiteralPath $corePath -PathType Leaf)) { Write-Check 'FAIL' 'PUBLISH' 'self-contained folder has no System.Private.CoreLib.dll, so the embedded runtime cannot be verified' }
                else {
                    $coreInfo = ConvertTo-VersionInfo (Get-ProductVersionText $corePath)
                    if ($null -eq $coreInfo) { Write-Check 'FAIL' 'PUBLISH' 'System.Private.CoreLib.dll is present and its version cannot be read' }
                    elseif (Test-Affected $coreInfo) { Write-Check 'FAIL' 'PUBLISH' "System.Private.CoreLib.dll $($coreInfo.Text) (the embedded runtime) is in the affected range" }
                    else { Write-Check 'PASS' 'PUBLISH' "System.Private.CoreLib.dll $($coreInfo.Text) (the embedded runtime) is not in the affected range" }
                }
            }

            # packages in the dependency manifests
            foreach ($deps in @(Get-ChildItem -LiteralPath $root -Filter '*.deps.json' -File)) {
                $json = Get-Content -LiteralPath $deps.FullName -Raw | ConvertFrom-Json
                $hits = @()
                foreach ($lib in $json.libraries.PSObject.Properties) {
                    $m = [regex]::Match($lib.Name, '^(System\.Text\.Json|System\.Formats\.Cbor|Microsoft\.Bcl\.Cryptography)/(.+)$')
                    if ($m.Success -and $lib.Value.type -eq 'package') { $hits += [pscustomobject]@{ Name = $m.Groups[1].Value; Text = $m.Groups[2].Value } }
                }
                $bad = @()
                foreach ($h in $hits) {
                    $info = ConvertTo-VersionInfo $h.Text
                    if ($null -eq $info) { $bad += "$($h.Name) $($h.Text) (unreadable version)" }
                    elseif (Test-Affected $info) { $bad += "$($h.Name) $($h.Text)" }
                }
                if ($bad.Count -gt 0) { Write-Check 'FAIL' 'PUBLISH' "$($deps.Name): vulnerable packages: $($bad -join '; ')" }
                else { Write-Check 'PASS' 'PUBLISH' ("{0}: no affected System.Text.Json, System.Formats.Cbor or Microsoft.Bcl.Cryptography package ({1} listed)" -f $deps.Name, $hits.Count) }
            }
        }
    }

    # ---- PROCESS -----------------------------------------------------------------------------------------------
    if ($ProcessId -gt 0) {
        $proc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
        if ($null -eq $proc) { Write-Check 'FAIL' 'PROCESS' "no process with id $ProcessId" }
        else {
            $core = $null
            try { $core = @($proc.Modules | Where-Object { $_.ModuleName -eq 'System.Private.CoreLib.dll' }) | Select-Object -First 1 } catch { $core = $null }
            if ($null -eq $core) { Write-Check 'FAIL' 'PROCESS' "process $ProcessId ($($proc.ProcessName)): System.Private.CoreLib.dll is not readable (not a .NET process, or access denied)" }
            else {
                $text = Get-ProductVersionText $core.FileName
                $info = ConvertTo-VersionInfo $text
                if ($null -eq $info) { Write-Check 'FAIL' 'PROCESS' "process $ProcessId ($($proc.ProcessName)): the version of $($core.FileName) cannot be read" }
                elseif (Test-Affected $info) { Write-Check 'FAIL' 'PROCESS' "process $ProcessId ($($proc.ProcessName)) runs System.Private.CoreLib $($info.Text), which is in the affected range; restart it on a patched runtime" }
                else { Write-Check 'PASS' 'PROCESS' "process $ProcessId ($($proc.ProcessName)) runs System.Private.CoreLib $($info.Text) from $($core.FileName)" }
            }
        }
    }

    Write-Check 'INFO' 'NOTE' 'the NU1903 warning for System.Text.Json 10.0.3 in the net9.0 target of AIFramework.Azure stays visible in restore and build output; see docs/security-runtime-gate.md'
    if ($script:Failures -gt 0) { Write-Output ("RESULT FAIL ({0} of {1} checks failed)" -f $script:Failures, $script:Checks); exit 1 }
    Write-Output ("RESULT PASS ({0} checks passed)" -f $script:Checks)
    exit 0
}
catch {
    Write-Output ("ERROR {0}" -f $_.Exception.Message)
    exit 2
}
