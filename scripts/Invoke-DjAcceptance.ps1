<#
.SYNOPSIS
  DJ acceptance kit for MixPilot v0.1 (task MP-REL-007, Part A): technical acceptance machinery and evidence.

.DESCRIPTION
  WARNING: port 5432, the connection string in appsettings.Development.json and the design-time default used by
  'dotnet ef' may point at your existing database. This script never uses them. A live run creates its OWN PostgreSQL
  cluster in a new, uniquely named folder, binds 127.0.0.1 on a random port (never 5432), uses a database that is never
  called 'mixpilot' and random credentials that exist only in memory, proves before every step that writes that the
  server that answers is the cluster it created, and starts the API ONLY through scripts\Start-Local.ps1 (which runs the
  runtime security gate and verifies the target). It never runs 'dotnet run' itself and never reads or touches an
  existing PostgreSQL instance, credential, backup folder or music library.

  This kit does NOT rate music and does NOT pass gate G7. Metadata-only checks prove constraint adherence, determinism
  and export validity; they never prove musical quality. Musical quality needs the human listening of a separate task.

  Modes (exactly one):
    -SelfTest -EvidenceRoot <scratch folder>   pure checks and a mock-driven rehearsal; no process, no network, no database
    -GenerateDatasetOnly -EvidenceRoot <root>  writes the deterministic synthetic library (seed 20261222) and its hash
    -Aggregate <run folder>                    reads completed rating forms and computes the thresholds (no services)
    -Run -EvidenceRoot <root>                  live run: disposable cluster, API through Start-Local.ps1, six evidence items
  Without a mode the script only prints this help and changes nothing.

  A corpus other than the synthetic library: -LibraryXml, a Rekordbox collection export (the only import that carries
  file locations, which the product's export needs), with a licence manifest (-LicenseManifest) that has one row per
  track (artist, title, version, licenseId, licenseEvidence, bpmSource, keySource, energySource, uncertainty).
  The owner's personal library is refused unless -PersonalLibraryAuthorization names, in a JSON file, the exact source
  and destination paths and the destination equals -LibraryXml. No audio is read by this script.

  Exit codes: 0 completed; 1 a check or safety rule failed; 2 unexpected error.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Invoke-DjAcceptance.ps1 -SelfTest -EvidenceRoot C:\scratch\djacc-selftest
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [switch]$Run,
    [switch]$GenerateDatasetOnly,
    [switch]$SelfTest,
    [string]$Aggregate,
    [string]$EvidenceRoot,
    [string]$ScenariosFile,
    [string]$PostgresBin = 'C:\Program Files\PostgreSQL\17\bin',
    [string]$ClusterParent = $env:TEMP,
    [string]$ApiUrl = 'http://localhost:5290',
    [string]$LibraryXml,
    [string]$LicenseManifest,
    [string]$PersonalLibraryAuthorization,
    [ValidateRange(1, 4)][int]$Raters = 2
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
$script:Repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$script:Seed = 20261222
$script:ExpectedDatasetSha256 = '8de87e11f6311700409b60b0be2b4566354a47f02ae0c7ee91b765f9557bdcc5'   # SHA-256 of the synthetic Rekordbox collection; the self-test and a live run refuse a generator that no longer produces it
$script:ApiHook = $null          # tests replace the HTTP layer
$script:ExternalHook = $null     # tests replace every external program
$script:Secrets = New-Object Collections.Generic.List[string]
$script:Calls = New-Object Collections.Generic.List[object]
$script:EvidenceDir = $null
$script:Results = New-Object Collections.Generic.List[object]
$utf8 = New-Object Text.UTF8Encoding($false)

# ------------------------------------------------------------------------------------------------ small helpers
function Hide-Secret([string]$Text) { foreach ($s in $script:Secrets) { if ($s -and $Text) { $Text = $Text.Replace($s, '<secret>') } }; return $Text }
function Say([string]$Text) { [Console]::Out.WriteLine((Hide-Secret $Text)) }
function Stop-Acceptance([string]$Message) { throw "REFUSED: $Message" }
$script:LiveExit = 2; $script:SelfTestExit = 2
$script:Notes = New-Object Collections.Generic.List[string]
function Add-Note([string]$Text) { $script:Notes.Add((Hide-Secret $Text)); Say "NOTE $Text" }
function Add-Result([string]$Name, [bool]$Ok, [string]$Detail = '') {
    $script:Results.Add([pscustomobject]@{ Name = $Name; Ok = $Ok; Detail = (Hide-Secret $Detail) })
    Say ("{0} {1}{2}" -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name, $(if ($Detail) { " :: $Detail" } else { '' }))
}
function Get-Sha256Bytes([byte[]]$Bytes) {
    $h = [Security.Cryptography.SHA256]::Create(); try { return (($h.ComputeHash($Bytes) | ForEach-Object { $_.ToString('x2') }) -join '') } finally { $h.Dispose() }
}
function Get-Sha256Text([string]$Text) { return Get-Sha256Bytes ($utf8.GetBytes($Text)) }
function Get-Sha256File([string]$Path) { return Get-Sha256Bytes ([IO.File]::ReadAllBytes($Path)) }
function Write-TextFile([string]$Path, [string]$Text) {
    $dir = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $dir)) { [void][IO.Directory]::CreateDirectory($dir) }
    [IO.File]::WriteAllText($Path, ($Text -replace "`r`n", "`n"), $utf8)
}
function Get-Prop($Object, [string]$Name, $Default = $null) {
    if ($null -eq $Object) { return $Default }
    $p = $Object.PSObject.Properties[$Name]
    if ($null -eq $p) { return $Default }
    return $p.Value
}
# Removes every inherited variable that could point a PostgreSQL client or the API at another database. Returns the names removed.
function Clear-InheritedEnvironment {
    $names = @(Get-ChildItem Env: | Where-Object { $_.Name -match '^(PG|ConnectionStrings__|MIXPILOT_|CUSTOMCONNSTR_)' } | ForEach-Object { $_.Name })
    foreach ($name in $names) { Remove-Item "Env:$name" }
    return $names
}
function Test-InsideGitRepository([string]$Path) {
    $d = New-Object IO.DirectoryInfo ([IO.Path]::GetFullPath($Path))
    while ($null -ne $d) { if (Test-Path -LiteralPath (Join-Path $d.FullName '.git')) { return $true }; $d = $d.Parent }
    return $false
}
function Invoke-External([string]$Exe, [string[]]$Arguments = @(), [switch]$AllowFailure) {
    if ($null -ne $script:ExternalHook) { return & $script:ExternalHook $Exe $Arguments }
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'     # native stderr lines must not become terminating errors
    try { $out = @(& $Exe @Arguments 2>&1); $code = $LASTEXITCODE } finally { $ErrorActionPreference = $previous }
    $text = Hide-Secret (($out | ForEach-Object { "$_" }) -join "`n")
    if ($code -ne 0 -and -not $AllowFailure) { throw "$([IO.Path]::GetFileName($Exe)) failed with exit code ${code}: $text" }
    return [pscustomobject]@{ Exit = $code; Text = $text }
}

# ------------------------------------------------------------------------------------------------ deterministic data
# A 32-bit linear congruential generator written out here, so the data does not depend on the .NET version.
$script:Rng = [long]0
function Set-RngSeed([long]$Seed) { $script:Rng = $Seed % 4294967296L }
function Get-RngNext([int]$Max) {
    $script:Rng = (($script:Rng * 1664525L) + 1013904223L) % 4294967296L
    return [int](($script:Rng -shr 16) % [long]$Max)
}
function Get-RngShuffle([int[]]$Items) {
    $a = @($Items)
    for ($i = $a.Count - 1; $i -gt 0; $i--) { $j = Get-RngNext ($i + 1); $t = $a[$i]; $a[$i] = $a[$j]; $a[$j] = $t }
    return $a
}

function New-SyntheticLibrary($Scenarios) {
    $ds = $Scenarios.dataset
    Set-RngSeed $script:Seed
    $moods = @('Deep', 'Uplifting', 'Dark', 'Groovy', 'Driving')
    $versions = @('Original', 'Extended', 'Club Mix')
    $rows = New-Object Collections.Generic.List[object]
    $n = 0
    foreach ($family in $ds.families) {
        for ($i = 0; $i -lt [int]$family.records; $i++) {
            $n++
            $span = [int]$family.bpmMax - [int]$family.bpmMin + 1
            $rows.Add([ordered]@{
                artist = ('Synthetic Artist {0:00}' -f ((Get-RngNext 60) + 1))
                title = ('Synthetic Track {0:000}' -f $n)
                version = $versions[(Get-RngNext 3)]
                durationSeconds = [int]$ds.durationSecondsMin + (Get-RngNext ([int]$ds.durationSecondsMax - [int]$ds.durationSecondsMin + 1))
                bpm = [int]$family.bpmMin + (Get-RngNext $span)
                musicalKey = ('{0}{1}' -f ((Get-RngNext 12) + 1), $(if ((Get-RngNext 2) -eq 0) { 'A' } else { 'B' }))
                energy = 2 + (Get-RngNext 9)
                genre = [string]$family.genre
                mood = $moods[(Get-RngNext 5)]
            })
        }
    }
    $unique = $rows.Count
    $order = Get-RngShuffle (0..($unique - 1))
    $k = 0
    for ($i = 0; $i -lt [int]$ds.missingKeyRecords; $i++) { $rows[$order[$k]].musicalKey = ''; $k++ }
    for ($i = 0; $i -lt [int]$ds.missingEnergyRecords; $i++) { $rows[$order[$k]].energy = ''; $k++ }
    for ($i = 0; $i -lt [int]$ds.duplicateRecords; $i++) {
        $src = $rows[$order[$k]]; $k++
        $copy = [ordered]@{}; foreach ($key in $src.Keys) { $copy[$key] = $src[$key] }
        $rows.Add($copy)
    }
    # A Rekordbox collection: it is the only import that carries file locations, and the product exports only tracks that have one.
    # The locations are invented (file://localhost/synthetic-acceptance/...); no file exists and none is ever read.
    $sb = New-Object Text.StringBuilder
    [void]$sb.Append("<?xml version=""1.0"" encoding=""UTF-8""?>`n<DJ_PLAYLISTS Version=""1.0.0"">`n<PRODUCT Name=""MixPilot synthetic acceptance library"" Version=""1.0"" Company=""synthetic""/>`n<COLLECTION Entries=""$($rows.Count)"">`n")
    $id = 0
    foreach ($r in $rows) {
        $id++
        $a = New-Object Collections.Generic.List[string]
        $a.Add("TrackID=""$id""")
        $a.Add("Name=""$([Security.SecurityElement]::Escape([string]$r.title))""")
        $a.Add("Artist=""$([Security.SecurityElement]::Escape([string]$r.artist))""")
        $a.Add("Mix=""$([Security.SecurityElement]::Escape([string]$r.version))""")
        $a.Add("Genre=""$([Security.SecurityElement]::Escape([string]$r.genre))""")
        $a.Add("TotalTime=""$($r.durationSeconds)""")
        $a.Add("AverageBpm=""$($r.bpm).00""")
        if ([string]$r.musicalKey -ne '') { $a.Add("Tonality=""$($r.musicalKey)""") }
        if ([string]$r.energy -ne '') { $a.Add("Comments=""Energy $($r.energy)""") }
        $a.Add("Location=""file://localhost/synthetic-acceptance/track-$('{0:000}' -f $id).mp3""")
        [void]$sb.Append('<TRACK ' + ($a -join ' ') + "/>`n")
    }
    [void]$sb.Append("</COLLECTION>`n<PLAYLISTS>`n<NODE Type=""0"" Name=""ROOT"" Count=""0""/>`n</PLAYLISTS>`n</DJ_PLAYLISTS>`n")
    $xml = $sb.ToString()
    return [pscustomobject]@{ Rows = $rows; Unique = $unique; Xml = $xml; Sha256 = (Get-Sha256Text $xml) }
}
function Read-RekordboxRows([string]$Text) {
    $settings = New-Object Xml.XmlReaderSettings; $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $reader = [Xml.XmlReader]::Create((New-Object IO.StringReader $Text), $settings)
    $doc = New-Object Xml.XmlDocument
    try { $doc.Load($reader) } finally { $reader.Close() }
    return @($doc.SelectNodes('/DJ_PLAYLISTS/COLLECTION/TRACK') | ForEach-Object { [pscustomobject]@{ artist = $_.GetAttribute('Artist'); title = $_.GetAttribute('Name'); version = $_.GetAttribute('Mix'); location = $_.GetAttribute('Location'); tonality = $_.GetAttribute('Tonality'); comments = $_.GetAttribute('Comments') } })
}

# ------------------------------------------------------------------------------------------------ scenarios and requests
function Read-Scenarios([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { Stop-Acceptance "scenarios file not found: $Path" }
    $s = (Get-Content -LiteralPath $Path -Raw) | ConvertFrom-Json
    if ((Get-Prop $s 'schema') -ne 'mixpilot-dj-acceptance-scenarios/1') { Stop-Acceptance 'the scenarios file has an unknown schema' }
    if ([int]$s.seed -ne $script:Seed) { Stop-Acceptance "the scenarios file seed is not $($script:Seed)" }
    $curves = @('gradualBuild', 'wave', 'peakAndCooldown', 'highEnergy', 'warmUp')
    $win = $s.windowSeconds
    if (@($s.scenarios).Count -lt 3) { Stop-Acceptance 'at least three scenarios are required' }
    $ids = @{}
    foreach ($sc in $s.scenarios) {
        $r = $sc.requirements
        if ([string]$sc.id -notmatch '^[A-Za-z0-9]{1,8}$') { Stop-Acceptance "scenario id '$($sc.id)' must be 1 to 8 letters or digits" }
        if ($ids.ContainsKey([string]$sc.id)) { Stop-Acceptance "duplicate scenario id $($sc.id)" }; $ids[[string]$sc.id] = $true
        if ([int]$r.durationSeconds -lt [int]$win.min -or [int]$r.durationSeconds -gt [int]$win.max) { Stop-Acceptance "scenario $($sc.id): duration outside 45 to 60 minutes" }
        # the engine stops once the elapsed time reaches the request, so a set ends between the request and the request plus one track
        if ([int]$r.durationSeconds + [int]$s.dataset.durationSecondsMax -gt [int]$win.max) { Stop-Acceptance "scenario $($sc.id): the request plus the longest track ($($s.dataset.durationSecondsMax) s) can end beyond 60 minutes" }
        if ([double]$r.minBpm -lt 20 -or [double]$r.maxBpm -gt 300 -or [double]$r.minBpm -gt [double]$r.maxBpm) { Stop-Acceptance "scenario $($sc.id): BPM range invalid" }
        if ($curves -notcontains [string]$r.energyCurve) { Stop-Acceptance "scenario $($sc.id): unknown energy curve" }
        if ([string]$r.mode -ne 'planning') { Stop-Acceptance "scenario $($sc.id): only planning mode is evaluated" }
        if ([string]$r.territory -notmatch '^[A-Z]{2}$') { Stop-Acceptance "scenario $($sc.id): territory must be two uppercase letters" }
    }
    $cats = @('neverUsed', 'recentlyImported', 'forgotten', 'underused')
    foreach ($c in @($s.rediscovery.on.categories)) { if ($cats -notcontains [string]$c) { Stop-Acceptance "unknown Rediscovery category $c" } }
    if (@($s.historySeed.sets).Count -lt 1) { Stop-Acceptance 'the history seed is empty' }
    foreach ($h in $s.historySeed.sets) {
        $kind = [string](Get-Prop $h 'kind' 'once')
        if ($kind -eq 'habitual') {
            if (@($s.scenarios | Where-Object { [string]$_.id -eq [string]$h.scenario }).Count -ne 1) { Stop-Acceptance "a habitual history set names the unknown scenario '$($h.scenario)'" }
            if ([int](Get-Prop $h 'saves' 0) -lt 2) { Stop-Acceptance 'a habitual history set must be saved at least twice (a track in one saved set is only underused)' }
        }
        elseif ($kind -eq 'once') { if ([int]$h.durationSeconds + [int]$s.dataset.durationSecondsMax -gt [int]$win.max) { Stop-Acceptance "a history set of $($h.durationSeconds) s can end beyond 60 minutes" } }
        else { Stop-Acceptance "unknown history set kind '$kind'" }
    }
    return $s
}
function ConvertTo-Requirements($Source, [bool]$RediscoveryOn, $Scenarios, [string[]]$Excluded = @()) {
    $r = [ordered]@{}
    foreach ($p in $Source.PSObject.Properties) { $r[$p.Name] = $p.Value }
    $r['excludedTrackIds'] = @($Excluded)
    if ($RediscoveryOn) { $r['rediscovery'] = [ordered]@{ categories = @($Scenarios.rediscovery.on.categories); scope = [string]$Scenarios.rediscovery.on.scope } }
    return $r
}
# The OFF and ON requests must differ only by the rediscovery member. Throws otherwise.
function Assert-PairDiffersOnlyByRediscovery($Off, $On) {
    $a = ($Off | ConvertTo-Json -Depth 10 -Compress)
    $copy = [ordered]@{}; foreach ($k in $On.Keys) { if ($k -ne 'rediscovery') { $copy[$k] = $On[$k] } }
    if (-not $On.Contains('rediscovery')) { Stop-Acceptance 'the ON request has no rediscovery member' }
    if ($Off.Contains('rediscovery')) { Stop-Acceptance 'the OFF request must not carry a rediscovery member' }
    if (($copy | ConvertTo-Json -Depth 10 -Compress) -ne $a) { Stop-Acceptance 'the OFF and ON requests differ in more than the rediscovery member' }
}

# ------------------------------------------------------------------------------------------------ HTTP layer
function Invoke-Api([string]$Method, [string]$Path, $Body = $null, [hashtable]$Headers = @{}, [string]$RawBody = $null, [string]$ContentType = 'application/json') {
    $json = $null; if ($null -ne $Body) { $json = ($Body | ConvertTo-Json -Depth 20 -Compress) }
    if ($RawBody) { $json = $RawBody }
    if ($null -ne $script:ApiHook) { $resp = & $script:ApiHook $Method $Path $json }
    else {
        $p = @{ Uri = ($script:ApiBase + $Path); Method = $Method; UseBasicParsing = $true; TimeoutSec = 180; Headers = $Headers }
        if ($null -ne $json) { $p.Body = $utf8.GetBytes($json); $p.ContentType = $ContentType }
        try { $r = Invoke-WebRequest @p; $resp = [pscustomobject]@{ Status = [int]$r.StatusCode; Text = [string]$r.Content } }
        catch [System.Net.WebException] {
            if ($null -eq $_.Exception.Response) { throw "no HTTP answer from $Method ${Path}: $($_.Exception.Message)" }
            $reader = New-Object IO.StreamReader ($_.Exception.Response.GetResponseStream())
            $resp = [pscustomobject]@{ Status = [int]$_.Exception.Response.StatusCode; Text = $reader.ReadToEnd() }
        }
    }
    $n = $script:Calls.Count + 1
    $reqName = ('requests\{0:000}-{1}.json' -f $n, $Method.ToLowerInvariant()); $resName = ('responses\{0:000}.json' -f $n)
    if ($script:EvidenceDir) {
        Write-TextFile (Join-Path $script:EvidenceDir $reqName) ("$Method $Path`n" + $(if ($RawBody) { "(raw body $($RawBody.Length) characters, SHA-256 $(Get-Sha256Text $RawBody); the file is library\library.xml)" } elseif ($json) { $json } else { '' }))
        Write-TextFile (Join-Path $script:EvidenceDir $resName) ("$($resp.Status)`n" + $resp.Text)
    }
    $script:Calls.Add([pscustomobject]@{ N = $n; Method = $Method; Path = $Path; Status = $resp.Status; RequestSha256 = (Get-Sha256Text ([string]$json)); ResponseSha256 = (Get-Sha256Text ([string]$resp.Text)) })
    $data = $null; $parsed = $null
    if ($resp.Text) { try { $parsed = $resp.Text | ConvertFrom-Json } catch { $parsed = $null } }
    if ($null -ne $parsed) { $data = Get-Prop $parsed 'data' }
    return [pscustomobject]@{ Status = $resp.Status; Text = $resp.Text; Json = $parsed; Data = $data; N = $n }
}
function Assert-Ok($Response, [string]$What) {
    if ($Response.Status -lt 200 -or $Response.Status -ge 300) {
        $code = Get-Prop $Response.Json 'code' ''
        throw "$What failed: HTTP $($Response.Status) $code"
    }
}
function Get-TrackKey($t) { return ('{0}|{1}|{2}' -f ([string]$t.artist).Trim().ToLowerInvariant(), ([string]$t.title).Trim().ToLowerInvariant(), ([string]$t.version).Trim().ToLowerInvariant()) }

# ------------------------------------------------------------------------------------------------ transition arithmetic (script estimates, not the product's score)
function Get-CamelotRelation([string]$From, [string]$To) {
    if ($From -notmatch '^(1[0-2]|[1-9])([AB])$') { return 'unknown' }
    $a = [int]$Matches[1]; $al = $Matches[2]
    if ($To -notmatch '^(1[0-2]|[1-9])([AB])$') { return 'unknown' }
    $b = [int]$Matches[1]; $bl = $Matches[2]
    $d = [Math]::Abs($a - $b); $d = [Math]::Min($d, 12 - $d)
    if ($a -eq $b -and $al -eq $bl) { return 'same' }
    if ($d -eq 1 -and $al -eq $bl) { return 'adjacent' }
    if ($d -eq 0 -and $al -ne $bl) { return 'relative' }
    return 'distant'
}
function Get-SetChecks($Tracks, $Library, $Requirements, $Window) {
    $ids = @($Tracks | ForEach-Object { [string]$_.trackId })
    $genreOk = $true; $bpmOk = $true; $jumps = 0; $drops = 0; $distant = 0; $unknown = 0; $sameArtist = 0
    $prev = $null
    foreach ($t in $Tracks) {
        $lib = $null; if ($Library.ContainsKey([string]$t.trackId)) { $lib = $Library[[string]$t.trackId] }
        if ($null -eq $lib -or [string]$lib.genre -ne [string]$Requirements.genre) { $genreOk = $false }
        $bpm = Get-Prop $t 'bpm'
        if ($null -eq $bpm -or [double]$bpm -lt [double]$Requirements.minBpm -or [double]$bpm -gt [double]$Requirements.maxBpm) { $bpmOk = $false }
        if ($null -ne $prev) {
            $pb = Get-Prop $prev 'bpm'; if ($null -ne $pb -and $null -ne $bpm -and [Math]::Abs([double]$bpm - [double]$pb) -gt 6) { $jumps++ }
            $pe = Get-Prop $prev 'energy'; $ce = Get-Prop $t 'energy'; if ($null -ne $pe -and $null -ne $ce -and ([int]$ce - [int]$pe) -le -3) { $drops++ }
            $rel = Get-CamelotRelation ([string](Get-Prop $prev 'musicalKey' '')) ([string](Get-Prop $t 'musicalKey' ''))
            if ($rel -eq 'distant') { $distant++ } elseif ($rel -eq 'unknown') { $unknown++ }
            if (([string]$prev.artist).Trim().ToLowerInvariant() -eq ([string]$t.artist).Trim().ToLowerInvariant()) { $sameArtist++ }
        }
        $prev = $t
    }
    return [ordered]@{
        trackCount = $ids.Count
        uniqueTracks = (@($ids | Select-Object -Unique).Count -eq $ids.Count)
        genreOk = $genreOk; bpmOk = $bpmOk
        bpmJumpsOver6 = $jumps; energyDropsOf3OrMore = $drops; estimatedDistantKeyTransitions = $distant; unknownKeyTransitions = $unknown
        adjacentSameArtist = $sameArtist
    }
}
function Test-SameTracks($A, $B) { return (((@($A | ForEach-Object { [string]$_.trackId })) -join ',') -eq ((@($B | ForEach-Object { [string]$_.trackId })) -join ',')) }

# ------------------------------------------------------------------------------------------------ safety guards (pure; also used by the self-test)
function Test-ClusterPlan([string]$Root, [int]$Port, [string]$Database, [string]$HostName, [int]$ApiPort) {
    if ($Port -eq 5432) { Stop-Acceptance 'port 5432 is never used' }
    if ($Port -eq $ApiPort -or $Port -eq 5290) { Stop-Acceptance 'the database port collides with the API port' }
    if ($Port -lt 1024 -or $Port -gt 65535) { Stop-Acceptance 'the database port is outside 1024 to 65535' }
    if ($Database -ieq 'mixpilot' -or $Database -notmatch '^djacc_[0-9a-f]{8}$') { Stop-Acceptance 'the database name must be djacc_<run id> and never mixpilot' }
    if ($HostName -ne '127.0.0.1') { Stop-Acceptance 'the host must be exactly 127.0.0.1' }
    if (Test-Path -LiteralPath $Root) { Stop-Acceptance "the cluster root already exists and is never reused: $Root" }
    if (Test-InsideGitRepository $Root) { Stop-Acceptance 'the cluster root lies inside a Git repository' }
}
function Test-OwnedRoot([string]$Root, [string]$ParentFolder, [string]$RunId) {
    $full = [IO.Path]::GetFullPath($Root); $parent = [IO.Path]::GetFullPath($ParentFolder).TrimEnd('\')
    if ($full -ne ($parent + '\mpdj-' + $RunId)) { return 'the root is not <parent>\mpdj-<run id>' }
    if (-not (Test-Path -LiteralPath $full -PathType Container)) { return 'the root does not exist' }
    if ((Get-Item -LiteralPath $full -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { return 'the root itself is a junction or symbolic link' }
    $marker = Join-Path $full 'owner.marker'
    if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) { return 'the ownership marker is missing' }
    if (([string](Get-Content -LiteralPath $marker -TotalCount 1)) -ne "mpdj|$RunId") { return 'the ownership marker does not name this run' }
    $reparse = @(Get-ChildItem -LiteralPath $full -Recurse -Force -ErrorAction SilentlyContinue | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })
    if ($reparse.Count -gt 0) { return 'the root contains a junction or symbolic link' }
    return $null
}
function Test-LibraryRules([string]$Xml, [string]$Manifest, [string]$Authorization) {
    if (-not $Xml) { return }
    if (-not (Test-Path -LiteralPath $Xml -PathType Leaf)) { Stop-Acceptance "library file not found: $Xml" }
    $full = [IO.Path]::GetFullPath($Xml)
    $music = [Environment]::GetFolderPath('MyMusic')
    if ((Get-Item -LiteralPath $full).Length -gt 16777216) { Stop-Acceptance 'the library file is larger than the 16 MiB import limit' }
    if ($Authorization) {
        if (-not (Test-Path -LiteralPath $Authorization -PathType Leaf)) { Stop-Acceptance 'authorization file not found' }
        $a = (Get-Content -LiteralPath $Authorization -Raw) | ConvertFrom-Json
        foreach ($f in @('sourcePath', 'destinationPath', 'approvedBy', 'date')) { if (-not (Get-Prop $a $f)) { Stop-Acceptance "the authorization lacks $f" } }
        if ([IO.Path]::GetFullPath([string]$a.destinationPath) -ne $full) { Stop-Acceptance 'the authorization destination does not equal -LibraryXml' }
        if ($full.StartsWith(([IO.Path]::GetFullPath([string]$a.sourcePath)).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { Stop-Acceptance 'the destination lies inside the source' }
        return
    }
    if ($music -and $full.StartsWith($music.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { Stop-Acceptance 'the library file lies in the Music folder; a personal library needs -PersonalLibraryAuthorization' }
    if (-not $Manifest) { Stop-Acceptance 'a library other than the synthetic one needs -LicenseManifest (one row per track)' }
    if (-not (Test-Path -LiteralPath $Manifest -PathType Leaf)) { Stop-Acceptance 'licence manifest not found' }
    $lib = @(Read-RekordboxRows ([IO.File]::ReadAllText($full))); $man = @(Import-Csv -LiteralPath $Manifest)
    if ($lib.Count -lt 1 -or $lib.Count -gt 5000) { Stop-Acceptance "the library has $($lib.Count) tracks (1 to 5000 are accepted)" }
    if ($man.Count -lt 1) { Stop-Acceptance 'the licence manifest is empty' }
    $need = @('artist', 'title', 'version', 'licenseId', 'licenseEvidence', 'bpmSource', 'keySource', 'energySource', 'uncertainty')
    foreach ($c in $need) { if (-not $man[0].PSObject.Properties[$c]) { Stop-Acceptance "the licence manifest lacks the column $c" } }
    if ($lib.Count -ne $man.Count) { Stop-Acceptance "the licence manifest has $($man.Count) rows for $($lib.Count) library tracks" }
    $keys = @{}; foreach ($m in $man) { if (-not $m.licenseId.Trim() -or -not $m.licenseEvidence.Trim()) { Stop-Acceptance 'a manifest row lacks licenseId or licenseEvidence' }; $keys[(Get-TrackKey $m)] = $true }
    foreach ($l in $lib) { if (-not $keys.ContainsKey((Get-TrackKey $l))) { Stop-Acceptance "no licence row for $($l.artist) - $($l.title)" } }
}

# ------------------------------------------------------------------------------------------------ disposable cluster (live only)
function Start-PostgresServer($c) {
    $exe = Join-Path $c.Bin 'pg_ctl.exe'
    $argv = @('-D', $c.Data, '-l', (Join-Path $c.Root 'postgres.log'), '-w', 'start')
    if ($null -ne $script:ExternalHook) { return Invoke-External $exe $argv }
    # Not captured: the server inherits the output handles, and a captured pipe would stay open as long as the server lives.
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = $exe; $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
    $psi.Arguments = (($argv | ForEach-Object { '"' + $_ + '"' }) -join ' ')
    $proc = [Diagnostics.Process]::Start($psi); $proc.WaitForExit(); $code = $proc.ExitCode; $proc.Dispose()
    return [pscustomobject]@{ Exit = $code; Text = '' }
}
# $Holder receives the cluster object as soon as it exists, so the caller's finally block can clean up after an interruption.
function New-DisposableCluster([string]$RunId, [string]$Parent, [string]$Bin, [int]$ApiPort, [hashtable]$Holder = @{}) {
    foreach ($tool in @('initdb', 'pg_ctl', 'pg_controldata', 'psql', 'createdb')) { if ($null -eq $script:ExternalHook -and -not (Test-Path -LiteralPath (Join-Path $Bin "$tool.exe") -PathType Leaf)) { Stop-Acceptance "PostgreSQL tool not found: $tool (set -PostgresBin)" } }
    $ver = (Invoke-External (Join-Path $Bin 'pg_ctl.exe') @('--version')).Text
    if ($ver -notmatch 'PostgreSQL\) 17\.') { Stop-Acceptance "PostgreSQL 17 is required, found: $ver" }
    $root = [IO.Path]::GetFullPath((Join-Path $Parent "mpdj-$RunId"))
    $port = Get-FreePort $ApiPort
    $db = "djacc_$RunId"; $user = "djacc_$RunId"
    Test-ClusterPlan $root $port $db '127.0.0.1' $ApiPort
    $c = [pscustomobject]@{ RunId = $RunId; Root = $root; Data = (Join-Path $root 'data'); Port = $port; Database = $db; User = $user; Password = $null; SystemIdentifier = $null; Started = $false; Removed = $false; ClusterName = "mpdj-$RunId"; Bin = $Bin; Version = $ver }
    $Holder['Cluster'] = $c
    try {
        [void][IO.Directory]::CreateDirectory($root)
        [IO.File]::WriteAllText((Join-Path $root 'owner.marker'), "mpdj|$RunId`n")        # the marker is written first: nothing is ever deleted without it
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        [void](Invoke-External 'icacls.exe' @($root, '/inheritance:r', '/grant:r', "*${sid}:(OI)(CI)F", '/grant:r', '*S-1-5-18:(OI)(CI)F', '/grant:r', '*S-1-5-32-544:(OI)(CI)F'))
        $env:PGPASSFILE = Join-Path $root 'pgpass'; [IO.File]::WriteAllText($env:PGPASSFILE, '')    # libpq never reads the user's own pgpass.conf
        $c.Password = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N'); $script:Secrets.Add($c.Password)
        $pw = Join-Path $root 'pwfile'; [IO.File]::WriteAllText($pw, $c.Password)
        [void](Invoke-External (Join-Path $Bin 'initdb.exe') @('-D', $c.Data, '-U', $c.User, '--encoding=UTF8', '--locale=C', '--auth-host=scram-sha-256', '--auth-local=scram-sha-256', "--pwfile=$pw"))
        if (Test-Path -LiteralPath $pw) { Remove-Item -LiteralPath $pw }
        [IO.File]::AppendAllText((Join-Path $c.Data 'postgresql.conf'), "`nlisten_addresses = '127.0.0.1'`nport = $port`ncluster_name = '$($c.ClusterName)'`n")
        $line = @((Invoke-External (Join-Path $Bin 'pg_controldata.exe') @('-D', $c.Data)).Text -split "`n" | Where-Object { $_ -match '^Database system identifier:' })[0]
        $c.SystemIdentifier = ([string]$line -split ':')[1].Trim()
        if ($c.SystemIdentifier -notmatch '^\d{10,}$') { Stop-Acceptance 'the cluster system identifier could not be read' }
        $c.Started = $true                                           # set before the start: an interruption during the start must still lead to a stop attempt
        $r = Start-PostgresServer $c
        if ($r.Exit -ne 0) { Stop-Acceptance "pg_ctl start failed (exit $($r.Exit)); see postgres.log in the run folder" }
        $env:PGPASSWORD = $c.Password
        Assert-Cluster $c
        [void](Invoke-External (Join-Path $Bin 'createdb.exe') @('-w', '-h', '127.0.0.1', '-p', "$port", '-U', $c.User, '-T', 'template0', '-E', 'UTF8', $db))
        return $c
    }
    catch {
        $why = $_.Exception.Message                                  # a partially created cluster: remove only what this run created, then report the original failure
        $note = 'cleanup not attempted'
        try { $note = (Remove-DisposableCluster $c $Parent).note } catch { $note = "cleanup failed: $($_.Exception.Message)" }
        throw "$why (cleanup of the partial cluster: $note)"
    }
}
$script:FixedPortForTest = 0
function Get-FreePort([int]$ApiPort) {
    if ($script:FixedPortForTest -gt 0) { return $script:FixedPortForTest }
    do {
        $l = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Loopback), 0
        $l.Start(); $n = $l.LocalEndpoint.Port; $l.Stop()
    } while ($n -eq 5432 -or $n -eq 5290 -or $n -eq $ApiPort -or $n -lt 1024)
    return $n
}
# Positive evidence that the server on the port is the cluster this run created. Throws otherwise.
function Assert-Cluster($c) {
    if ($c.Port -eq 5432) { Stop-Acceptance 'SAFETY: port 5432' }
    $why = Test-OwnedRoot $c.Root (Split-Path -Parent $c.Root) $c.RunId
    if ($why) { Stop-Acceptance "SAFETY: $why" }
    $sql = "select current_setting('cluster_name') || '|' || current_setting('data_directory') || '|' || current_setting('port') || '|' || current_setting('listen_addresses') || '|' || (select system_identifier::text from pg_control_system())"
    $r = Invoke-External (Join-Path $c.Bin 'psql.exe') @('-X', '-A', '-t', '-q', '-w', '-v', 'ON_ERROR_STOP=1', '-h', '127.0.0.1', '-p', "$($c.Port)", '-U', $c.User, '-d', 'postgres', '-c', $sql)
    $f = ([string]$r.Text).Trim().Split('|')
    if ($f.Count -ne 5 -or $f[0] -ne $c.ClusterName -or [IO.Path]::GetFullPath($f[1]) -ne [IO.Path]::GetFullPath($c.Data) -or $f[2] -ne "$($c.Port)" -or $f[3] -ne '127.0.0.1' -or $f[4] -ne $c.SystemIdentifier) {
        Stop-Acceptance 'SAFETY: the server that answers is not the cluster created by this run'
    }
}
function Remove-DisposableCluster($c, [string]$Parent) {
    $record = [ordered]@{ runId = $c.RunId; root = ('<cluster parent>\mpdj-' + $c.RunId); serverStopped = $false; deleted = $false; note = '' }
    if ($c.Removed) { $record.serverStopped = $true; $record.deleted = $true; $record.note = 'already removed'; return $record }
    $why = Test-OwnedRoot $c.Root $Parent $c.RunId
    if ($why) { $record.root = $c.Root; $record.note = "nothing deleted: $why"; return $record }
    # a server may be running even if the start did not report success: stop it whenever its pid file exists
    if ($c.Started -or (Test-Path -LiteralPath (Join-Path $c.Data 'postmaster.pid'))) {
        if (Test-Path -LiteralPath (Join-Path $c.Data 'postmaster.pid')) {
            $r = Invoke-External (Join-Path $c.Bin 'pg_ctl.exe') @('-D', $c.Data, '-m', 'fast', '-w', 'stop') -AllowFailure
            if ($r.Exit -ne 0) { $record.root = $c.Root; $record.note = 'the server did not stop; the folder is kept: stop it by hand with pg_ctl -D <root>\data -m fast stop, then delete the folder named in root'; return $record }
        }
        $c.Started = $false
    }
    $record.serverStopped = $true
    if (Test-Path -LiteralPath (Join-Path $c.Data 'postmaster.pid')) { $record.root = $c.Root; $record.note = 'postmaster.pid still exists; the folder is kept'; return $record }
    Remove-Item -LiteralPath $c.Root -Recurse -Force
    $record.deleted = -not (Test-Path -LiteralPath $c.Root)
    if ($record.deleted) { $c.Removed = $true; $record.note = 'the run-owned folder was deleted' } else { $record.root = $c.Root; $record.note = 'deletion incomplete' }
    return $record
}
$script:StartLocalPath = Join-Path $PSScriptRoot 'Start-Local.ps1'
# Start-Local.ps1 output is never stored as it is. Only lines that match one of these patterns are kept (the pattern names the exact
# disposable target of this run); a refusal line is kept in sanitised form; everything else (build output, EF diagnostics, anything
# that could carry a connection string or a credential) is counted and dropped.
$script:StartLocalInfo = $null
function ConvertTo-StartLocalEvidence([string]$Text, [int]$ExitCode, $Cluster) {
    $target = '127\.0\.0\.1:{0}/{1}/{2}' -f [int]$Cluster.Port, [regex]::Escape([string]$Cluster.Database), [regex]::Escape([string]$Cluster.User)
    $rules = [ordered]@{
        gate       = '^runtime gate: PASS \(installed runtimes only; [^)]*\)$'
        target     = "^target verified: $target, cluster (\d+)$"
        migrations = "^migrations: (\d+) applied, in order, none pending \($target\)$"
        started    = '^START OK: the API answers /health/ready on http://(localhost|127\.0\.0\.1):\d+ \(stop it with -Stop\)$'
    }
    $kept = New-Object Collections.Generic.List[string]; $found = @{}; $omitted = 0
    foreach ($line in ($Text -split "`r?`n")) {
        $l = $line.Trim(); if (-not $l) { continue }
        $hit = $false
        foreach ($k in $rules.Keys) { if ($l -match $rules[$k]) { $found[$k] = $Matches[1]; $kept.Add($l); $hit = $true; break } }
        if ($hit) { continue }
        if ($l -match '^START REFUSED: (.{1,300})$') {
            $reason = $Matches[1]
            if ($reason -match '(?i)(password|pwd|username|user id|host|server)\s*=' -or $reason -match '(?i)postgres(ql)?://') { $kept.Add('START REFUSED: (text omitted: it contains connection settings)') }
            else { $kept.Add('START REFUSED: ' + (Hide-Secret $reason)) }
        }
        elseif ($l -match '^START ERROR') { $kept.Add('START ERROR: (message omitted)') }
        else { $omitted++ }
    }
    $problems = New-Object Collections.Generic.List[string]
    if ($ExitCode -ne 0) { $problems.Add("Start-Local.ps1 exit code $ExitCode") }
    foreach ($k in $rules.Keys) { if (-not $found.ContainsKey($k)) { $problems.Add("missing line: $k") } }
    if ($found.ContainsKey('target') -and [string]$found['target'] -ne [string]$Cluster.SystemIdentifier) { $problems.Add('the verified system identifier is not the one of the cluster this run created') }
    if ($found.ContainsKey('migrations') -and [int]$found['migrations'] -lt 1) { $problems.Add('no migration is reported as applied') }
    return [pscustomobject]@{ Ok = ($problems.Count -eq 0); Exit = $ExitCode; Lines = $kept.ToArray(); Omitted = $omitted; Problems = $problems.ToArray() }
}
function Save-StartLocalEvidence($Evidence) {
    if (-not $script:EvidenceDir) { return }
    $out = @('# Start-Local.ps1 evidence: only allowlisted status lines; every other line of its output was omitted (counted below)', "exitCode: $($Evidence.Exit)", "omittedLines: $($Evidence.Omitted)", "verified: $($Evidence.Ok)") + @($Evidence.Problems | ForEach-Object { "problem: $_" }) + @($Evidence.Lines)
    $path = Join-Path $script:EvidenceDir 'start-local.txt'
    Write-TextFile $path ($out -join "`n")
    $script:StartLocalInfo = [ordered]@{ file = 'start-local.txt'; exitCode = $Evidence.Exit; verified = $Evidence.Ok; sha256 = (Get-Sha256File $path) }
}
function Start-AcceptanceApi($c, [string]$Url) {
    $start = $script:StartLocalPath
    if ($null -eq $script:ExternalHook -and -not (Test-Path -LiteralPath $start -PathType Leaf)) { Stop-Acceptance 'scripts\Start-Local.ps1 not found' }
    $env:MIXPILOT_LOCAL_CONNECTION = "Host=127.0.0.1;Port=$($c.Port);Database=$($c.Database);Username=$($c.User);Password=$($c.Password)"
    try {
        $r = Invoke-External 'powershell.exe' @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $start, '-PostgresBin', $c.Bin, '-ApplyMigrations', '-ExpectedSystemIdentifier', $c.SystemIdentifier, '-ApiUrl', $Url, '-WaitSeconds', '600') -AllowFailure
    } finally { Remove-Item Env:MIXPILOT_LOCAL_CONNECTION -ErrorAction SilentlyContinue }
    $evidence = ConvertTo-StartLocalEvidence ([string]$r.Text) ([int]$r.Exit) $c
    Save-StartLocalEvidence $evidence
    if (-not $evidence.Ok) { Stop-Acceptance ("Start-Local.ps1 did not complete a verified start: " + (($evidence.Problems + @($evidence.Lines | Where-Object { $_ -like 'START *' })) -join '; ')) }
    return $evidence
}
function Stop-AcceptanceApi {
    $start = $script:StartLocalPath
    $r = Invoke-External 'powershell.exe' @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $start, '-Stop') -AllowFailure
    return $r
}

# Reads every library track's saved-set count from the product (GET /insights/library/tracks). Returns the counts and whether the product reports its history as complete.
function Get-LibraryUsage {
    $actual = @{}; $complete = $true; $page = 1
    do {
        $u = Invoke-Api 'GET' "/api/v1/insights/library/tracks?pageNumber=$page&pageSize=100"; Assert-Ok $u 'library usage counts'
        $pg = Get-Prop $u.Data 'tracks'
        foreach ($t in @(Get-Prop $pg 'items' @())) { $actual[[string]$t.trackId] = [int](Get-Prop $t 'allTimeSavedSetCount' -1) }
        $integrity = Get-Prop $u.Data 'integrity'; if ($null -ne $integrity -and (Get-Prop $integrity 'complete' $true) -eq $false) { $complete = $false }
        $pages = [int](Get-Prop $pg 'totalPages' 1); $page++
    } while ($page -le $pages)
    return [pscustomobject]@{ Actual = $actual; Complete = $complete }
}
# ------------------------------------------------------------------------------------------------ the acceptance pipeline (HTTP only)
function Invoke-AcceptancePipeline($Scenarios, [string]$LibraryText, [string]$DatasetSha256, [string]$Dir, [int]$RaterCount) {
    $script:EvidenceDir = $Dir
    $win = $Scenarios.windowSeconds
    $cap = Invoke-Api 'GET' '/api/v1/capabilities'; Assert-Ok $cap 'capabilities'
    $features = @(Get-Prop $cap.Data 'enabledFeatures' @())
    foreach ($f in @('rediscovery', 'setJourneys', 'setHealth', 'setEligibility')) { if ($features -notcontains $f) { Stop-Acceptance "the API does not advertise the capability $f" } }
    Add-Result 'capabilities: rediscovery, setJourneys, setHealth and setEligibility are advertised' $true
    Write-TextFile (Join-Path $Dir 'library\library.xml') $LibraryText
    $rows = @(Read-RekordboxRows $LibraryText).Count
    if ($rows -lt 1 -or $rows -gt 5000) { Stop-Acceptance "the library has $rows tracks (1 to 5000 are accepted)" }
    $imp = Invoke-Api 'POST' '/api/v1/imports/rekordbox?authorizationConfirmed=true' $null @{ 'Idempotency-Key' = ('djacc-import-{0}' -f $DatasetSha256.Substring(0, 12)) } $LibraryText 'application/xml'
    Assert-Ok $imp 'Rekordbox import'
    $created = [int](Get-Prop $imp.Data 'createdCount' 0); $skipped = [int](Get-Prop $imp.Data 'skippedDuplicateCount' 0); $invalid = [int](Get-Prop $imp.Data 'skippedInvalidCount' 0)
    Add-Result 'import: every track was either created or skipped as a duplicate, none was invalid' (($created + $skipped) -eq $rows -and $invalid -eq 0) "tracks $rows, created $created, skipped duplicates $skipped, invalid $invalid"
    if (($created + $skipped) -ne $rows -or $invalid -ne 0) { Stop-Acceptance 'the import did not account for every track' }
    $library = @{}; $page = 1
    do {
        $tr = Invoke-Api 'GET' "/api/v1/tracks?pageNumber=$page&pageSize=100"; Assert-Ok $tr 'track list'
        foreach ($t in @(Get-Prop $tr.Data 'items' @())) { $library[[string]$t.id] = $t }
        $pages = [int](Get-Prop $tr.Data 'totalPages' 1); $page++
    } while ($page -le $pages)
    Add-Result 'library: every created track is listed' ($library.Count -eq $created) "listed $($library.Count), created $created"
    if ($library.Count -ne $created) { Stop-Acceptance 'the library listing does not match the import' }
    $eligible = @{}
    foreach ($sc in $Scenarios.scenarios) {
        $el = Invoke-Api 'POST' '/api/v1/sets/eligibility' (ConvertTo-Requirements $sc.requirements $false $Scenarios); Assert-Ok $el "eligibility $($sc.id)"
        $cnt = [int](Get-Prop $el.Data 'eligibleCount' 0)
        $eligible[[string]$sc.id] = $cnt
        Add-Result "eligibility: scenario $($sc.id) has enough eligible tracks" ($cnt -ge 30) "eligible $cnt"
        if ($cnt -lt 30) { Stop-Acceptance "scenario $($sc.id) has only $cnt eligible tracks (at least 30 are needed)" }
    }
    # 1 history, in file order. A habitual set is the scenario's own request saved several times with no exclusions (the tracks an ordinary
    #   generation picks end up in two saved sets); a once-used set excludes every track its family already used (each track is in one saved set).
    $usedByFamily = @{}; $expected = @{}; $historyLog = New-Object Collections.Generic.List[object]; $h = 0
    $territory = [string]$Scenarios.scenarios[0].requirements.territory
    foreach ($hs in $Scenarios.historySeed.sets) {
        $h++; $kind = [string](Get-Prop $hs 'kind' 'once')
        if ($kind -eq 'habitual') {
            $sc = @($Scenarios.scenarios | Where-Object { [string]$_.id -eq [string]$hs.scenario })[0]
            $fam = [string]$sc.requirements.genre; $saves = [int]$hs.saves
            if (-not $usedByFamily.ContainsKey($fam)) { $usedByFamily[$fam] = New-Object Collections.Generic.List[string] }
            $req = ConvertTo-Requirements $sc.requirements $false $Scenarios
        }
        else {
            $fam = [string]$hs.family; $saves = 1
            if (-not $usedByFamily.ContainsKey($fam)) { $usedByFamily[$fam] = New-Object Collections.Generic.List[string] }
            $req = [ordered]@{ durationSeconds = [int]$hs.durationSeconds; minBpm = [double]$hs.minBpm; maxBpm = [double]$hs.maxBpm; genre = $fam; energyCurve = [string]$hs.energyCurve; mode = 'planning'; territory = $territory; excludedTrackIds = @($usedByFamily[$fam]) }
        }
        $firstIds = $null
        for ($k = 1; $k -le $saves; $k++) {
            $label = $(if ($saves -gt 1) { 'acc-history-{0:00}-save{1}' -f $h, $k } else { 'acc-history-{0:00}' -f $h })
            $g = Invoke-Api 'POST' '/api/v1/sets/generate' ([ordered]@{ name = $label; requirements = $req }) @{ 'Idempotency-Key' = ('djacc-history-{0}-{1:00}-{2}' -f $DatasetSha256.Substring(0, 12), $h, $k) }
            Assert-Ok $g "history set $h save $k"
            $ids = @(@(Get-Prop $g.Data 'tracks' @()) | ForEach-Object { [string]$_.trackId })
            if ($k -eq 1) { $firstIds = $ids } elseif (($ids -join ',') -ne ($firstIds -join ',')) { Stop-Acceptance "history set ${h}: saving the habitual request again produced other tracks, so those tracks would not be reused" }
            foreach ($id in $ids) { $expected[$id] = 1 + $(if ($expected.ContainsKey($id)) { [int]$expected[$id] } else { 0 }); if ($k -eq 1) { $usedByFamily[$fam].Add($id) } }
            $historyLog.Add([ordered]@{ n = $h; kind = $kind; save = $k; family = $fam; setId = [string](Get-Prop $g.Data 'id'); trackCount = $ids.Count })
        }
    }
    Write-TextFile (Join-Path $Dir 'history\history.json') ($historyLog | ConvertTo-Json -Depth 6)
    # 1b the usage counts are read back from the API and must equal the seed; the comparison below depends on them
    $usage = Get-LibraryUsage; $actual = $usage.Actual; $complete = $usage.Complete
    $usageRows = New-Object Collections.Generic.List[object]; $wrong = New-Object Collections.Generic.List[string]; $nNever = 0; $nOnce = 0; $nHabitual = 0
    foreach ($id in @($library.Keys | Sort-Object)) {
        $want = $(if ($expected.ContainsKey($id)) { [int]$expected[$id] } else { 0 }); $have = $(if ($actual.ContainsKey($id)) { [int]$actual[$id] } else { -1 })
        if ($want -eq 0) { $nNever++ } elseif ($want -eq 1) { $nOnce++ } else { $nHabitual++ }
        if ($want -ne $have) { $wrong.Add($id) }
        $usageRows.Add([ordered]@{ trackId = $id; seededSavedSets = $want; reportedSavedSets = $have })
    }
    Write-TextFile (Join-Path $Dir 'history\usage-counts.json') ([ordered]@{ neverUsed = $nNever; usedOnce = $nOnce; habitual = $nHabitual; integrityComplete = $complete; tracks = $usageRows.ToArray() } | ConvertTo-Json -Depth 6)
    $usageOk = ($wrong.Count -eq 0) -and $complete
    Add-Result 'history: the saved-set usage counts read from the API equal the seed' $usageOk "never used $nNever, used once $nOnce, habitually reused $nHabitual, differing $($wrong.Count), integrity complete $complete"
    if (-not $usageOk) { Stop-Acceptance 'the saved-set usage counts read from the API differ from the seeded history; the Rediscovery comparison would not mean what it claims' }
    if ($nOnce -eq 0 -or $nHabitual -eq 0) { Add-Note "history: the seed has $nOnce once-used and $nHabitual habitually reused tracks; without both, Rediscovery may have nothing to discriminate (see the effectiveness table)" }
    # 2 previews, nothing saved: each scenario OFF and ON, each twice
    $items = New-Object Collections.Generic.List[object]
    foreach ($sc in $Scenarios.scenarios) {
        $off = ConvertTo-Requirements $sc.requirements $false $Scenarios
        $on = ConvertTo-Requirements $sc.requirements $true $Scenarios
        Assert-PairDiffersOnlyByRediscovery $off $on
        foreach ($cfg in @('off', 'on')) {
            $req = $(if ($cfg -eq 'on') { $on } else { $off })
            $first = Invoke-Api 'POST' '/api/v1/sets/journeys' $req; Assert-Ok $first "journeys $($sc.id) $cfg"
            $second = Invoke-Api 'POST' '/api/v1/sets/journeys' $req; Assert-Ok $second "journeys $($sc.id) $cfg (repeat)"
            $d1 = @(Get-Prop $first.Data 'drafts' @()) | Where-Object { [string]$_.variant -eq 'best' } | Select-Object -First 1
            $d2 = @(Get-Prop $second.Data 'drafts' @()) | Where-Object { [string]$_.variant -eq 'best' } | Select-Object -First 1
            if ($null -eq $d1 -or $null -eq $d2) { Stop-Acceptance "no best draft for scenario $($sc.id) $cfg" }
            $items.Add([pscustomobject]@{ Scenario = [string]$sc.id; Config = $cfg; Requirements = $req; Draft = $d1; Deterministic = (Test-SameTracks $d1.tracks $d2.tracks); Label = $null })
        }
    }
    # 3 automated checks on the previews
    $checks = New-Object Collections.Generic.List[object]
    foreach ($it in $items) {
        $d = $it.Draft; $tracks = @($d.tracks)
        $c = Get-SetChecks $tracks $library $it.Requirements $win
        $dur = [int](Get-Prop $d 'durationSeconds' 0)
        $red = Get-Prop $d 'rediscovery'
        $it | Add-Member -NotePropertyName Checks -NotePropertyValue $c
        $row = [ordered]@{ scenario = $it.Scenario; config = $it.Config; tracks = $c.trackCount; durationSeconds = $dur
            durationInWindow = ($dur -ge [int]$win.min -and $dur -le [int]$win.max); uniqueTracks = $c.uniqueTracks; genreOk = $c.genreOk; bpmOk = $c.bpmOk
            deterministic = $it.Deterministic; healthScore = (Get-Prop $d 'healthScore'); healthGrade = (Get-Prop $d 'healthGrade')
            bpmJumpsOver6 = $c.bpmJumpsOver6; energyDropsOf3OrMore = $c.energyDropsOf3OrMore; estimatedDistantKeyTransitions = $c.estimatedDistantKeyTransitions
            unknownKeyTransitions = $c.unknownKeyTransitions; adjacentSameArtist = $c.adjacentSameArtist
            rediscoveryStatus = [string](Get-Prop $red 'status' 'off'); rediscoveryReason = [string](Get-Prop $red 'reason' ''); rediscoveryMatching = (Get-Prop $red 'matchingEligibleTracks'); rediscoverySelected = (Get-Prop $red 'selectedTracks') }
        $checks.Add($row)
        $ok = $row.durationInWindow -and $row.uniqueTracks -and $row.genreOk -and $row.bpmOk -and $row.deterministic
        Add-Result "set $($it.Scenario)/$($it.Config): duration 45-60 min, unique tracks, genre, BPM range and determinism" $ok "duration $dur s, $($c.trackCount) tracks"
        $it | Add-Member -NotePropertyName CheckRow -NotePropertyValue $row
    }
    # 3a the previews must not have changed the history they read: OFF and ON are compared under the same saved-set counts
    $after = Get-LibraryUsage; $changedIds = New-Object Collections.Generic.List[string]
    foreach ($id in @($library.Keys)) { $was = $(if ($actual.ContainsKey($id)) { [int]$actual[$id] } else { -1 }); $now = $(if ($after.Actual.ContainsKey($id)) { [int]$after.Actual[$id] } else { -1 }); if ($was -ne $now) { $changedIds.Add($id) } }
    $unchanged = ($changedIds.Count -eq 0) -and $after.Complete
    Add-Result 'history: the saved-set usage counts are unchanged after all previews, so Rediscovery OFF and ON were compared under the same history' $unchanged "tracks whose count changed: $($changedIds.Count)"
    if (-not $unchanged) { Stop-Acceptance 'the saved-set usage counts changed while the previews ran; the OFF and ON previews did not share one history' }
    # 3b per scenario: what Rediscovery had to work with and what it changed. "applied" only says the preference was evaluated and kept.
    $cmp = New-Object Collections.Generic.List[object]
    foreach ($sc in $Scenarios.scenarios) {
        $o = @($items | Where-Object { $_.Scenario -eq [string]$sc.id -and $_.Config -eq 'off' })[0]; $n = @($items | Where-Object { $_.Scenario -eq [string]$sc.id -and $_.Config -eq 'on' })[0]
        $oi = @(@($o.Draft.tracks) | ForEach-Object { [string]$_.trackId }); $ni = @(@($n.Draft.tracks) | ForEach-Object { [string]$_.trackId })
        $posDiff = 0; $max = [Math]::Max($oi.Count, $ni.Count)
        for ($i = 0; $i -lt $max; $i++) { if ($i -ge $oi.Count -or $i -ge $ni.Count -or $oi[$i] -ne $ni[$i]) { $posDiff++ } }
        $onlyOff = @($oi | Where-Object { $ni -notcontains $_ }).Count; $onlyOn = @($ni | Where-Object { $oi -notcontains $_ }).Count
        $elig = [int]$eligible[[string]$sc.id]; $matching = $n.CheckRow['rediscoveryMatching']; $status = [string]$n.CheckRow.rediscoveryStatus
        $strict = ($null -ne $matching) -and ([int]$matching -lt $elig)
        $row = [ordered]@{ scenario = [string]$sc.id; eligibleCandidates = $elig; rediscoveryMatching = $matching; matchingIsStrictSubset = $strict; rediscoveryStatus = $status
            selectionDiffers = ($posDiff -gt 0); positionsDiffering = $posDiff; tracksOnlyInOff = $onlyOff; tracksOnlyInOn = $onlyOn
            durationOffSeconds = $o.CheckRow.durationSeconds; durationOnSeconds = $n.CheckRow.durationSeconds; healthOff = $o.CheckRow.healthScore; healthOn = $n.CheckRow.healthScore
            comparisonInformative = (($status -eq 'applied') -and $strict) }
        $cmp.Add($row)
        if ($status -eq 'applied' -and $posDiff -eq 0) { Add-Note ("scenario $($sc.id): Rediscovery was applied but ON and OFF are the same tracks in the same positions" + $(if (-not $strict) { " (every eligible track matched: $matching of $elig), so the preference had nothing to discriminate" } else { " ($matching of $elig eligible tracks matched)" })) }
        elseif ($status -ne 'applied') { Add-Note "scenario $($sc.id): Rediscovery was not applied ($([string]$n.CheckRow.rediscoveryReason))" }
    }
    Write-TextFile (Join-Path $Dir 'rediscovery-comparison.json') ($cmp.ToArray() | ConvertTo-Json -Depth 6)
    Write-TextFile (Join-Path $Dir 'rediscovery-comparison.csv') ((@(($cmp[0].Keys -join ',')) + @($cmp | ForEach-Object { $r = $_; (($r.Keys | ForEach-Object { [string]$r[$_] }) -join ',') })) -join "`n")
    Write-TextFile (Join-Path $Dir 'automated-checks.csv') ((@(($checks[0].Keys -join ',')) + @($checks | ForEach-Object { $r = $_; (($r.Keys | ForEach-Object { [string]$r[$_] }) -join ',') })) -join "`n")
    # 4 blinded playlists and forms
    $rngBytes = New-Object byte[] ($items.Count * 4); $rng = New-Object Security.Cryptography.RNGCryptoServiceProvider; $rng.GetBytes($rngBytes); $rng.Dispose()
    $sortKeys = for ($i = 0; $i -lt $items.Count; $i++) { [pscustomobject]@{ Index = $i; Key = [BitConverter]::ToUInt32($rngBytes, $i * 4) } }
    $n = 0
    foreach ($k in ($sortKeys | Sort-Object Key)) { $n++; $items[$k.Index].Label = $n }
    foreach ($it in $items) {
        $lines = New-Object Collections.Generic.List[string]; $lines.Add('#EXTM3U')
        foreach ($t in @($it.Draft.tracks)) { $name = '{0} - {1} ({2})' -f $t.artist, $t.title, $t.version; $lines.Add("#EXTINF:$([int]$t.durationSeconds),$name"); $lines.Add($name) }
        Write-TextFile (Join-Path $Dir ("listening\set-{0}.m3u8" -f $it.Label)) ($lines -join "`n")
        Write-TextFile (Join-Path $Dir ("previews\{0}-{1}.json" -f $it.Scenario, $it.Config)) ($it.Draft | ConvertTo-Json -Depth 20)
    }
    $key = [ordered]@{ note = 'SEALED: open only after every rating form is in. Raters never see scenario, Rediscovery state, health score or explanations.'; items = @($items | Sort-Object Label | ForEach-Object { [ordered]@{ label = "set-$($_.Label)"; scenario = $_.Scenario; rediscovery = $_.Config } }) }
    Write-TextFile (Join-Path $Dir 'blinding\key.json') ($key | ConvertTo-Json -Depth 6)
    $dims = @('Track selection', 'Transition compatibility', 'Energy progression', 'Musical coherence', 'Constraint adherence', 'Overall usability')
    for ($r = 1; $r -le $RaterCount; $r++) { foreach ($it in $items) {
        $f = @('raterId,item,dimension,score,evidence') + @($dims | ForEach-Object { "rater-$r,set-$($it.Label),$_,," })
        Write-TextFile (Join-Path $Dir ("forms\rater-{0}-set-{1}.csv" -f $r, $it.Label)) ($f -join "`n") } }
    Write-TextFile (Join-Path $Dir 'defects.csv') 'id,severity,item,position,description,evidence,steps,foundBy'
    # 5 only now: save the six sets. POST /sets/generate regenerates from the saved-set history as it is at that moment, and every save changes
    #   that history, so a regeneration can differ from its preview. The preview is therefore saved with the supported edit endpoint (PUT
    #   /sets/{id}/tracks, origin manual-edit): the saved set then holds exactly the previewed, blinded tracks, and the exports describe them.
    #   Saved OFF and ON sets were created under different histories and are never compared with each other.
    $saved = New-Object Collections.Generic.List[object]; $savedBefore = 0
    foreach ($it in $items) {
        $g = Invoke-Api 'POST' '/api/v1/sets/generate' ([ordered]@{ name = ("acc-{0}-{1}" -f $it.Scenario, $it.Config); requirements = $it.Requirements }) @{ 'Idempotency-Key' = ('djacc-save-{0}-{1}-{2}' -f $DatasetSha256.Substring(0, 12), $it.Scenario, $it.Config) }
        Assert-Ok $g "save $($it.Scenario) $($it.Config)"
        $id = [string](Get-Prop $g.Data 'id')
        $regenerationSame = Test-SameTracks $it.Draft.tracks (Get-Prop $g.Data 'tracks' @())
        $ed = Invoke-Api 'PUT' "/api/v1/sets/$id/tracks" ([ordered]@{ expectedRevision = [int](Get-Prop $g.Data 'revision' 1); orderedTrackIds = @(@($it.Draft.tracks) | ForEach-Object { [string]$_.trackId }); lockedTrackIds = @() })
        Assert-Ok $ed "set the saved set $id to its previewed tracks"
        $same = Test-SameTracks $it.Draft.tracks (Get-Prop $ed.Data 'tracks' @())
        Add-Result "save: set $($it.Scenario)/$($it.Config) holds exactly its previewed tracks" $same "regeneration at save time $(if ($regenerationSame) { 'equalled' } else { 'differed from' }) the preview"
        $hl = Invoke-Api 'GET' "/api/v1/sets/$id/health"; Assert-Ok $hl "health $id"
        $flags = @(@(Get-Prop $hl.Data 'transitions' @()) | ForEach-Object { @(Get-Prop $_ 'flags' @()) })
        $m3 = Invoke-Api 'GET' "/api/v1/sets/$id/export?format=m3u8"; Assert-Ok $m3 "export m3u8 $id"
        $rb = Invoke-Api 'GET' "/api/v1/sets/$id/export?format=rekordbox"; Assert-Ok $rb "export rekordbox $id"
        $inc = [int](Get-Prop $m3.Data 'includedCount' 0); $skip = @(Get-Prop $m3.Data 'skippedTracks' @()).Count
        $content = [string](Get-Prop $m3.Data 'content' '')
        $titles = @(@(Get-Prop $ed.Data 'tracks' @()) | ForEach-Object { [string]$_.title })
        $pos = -1; $orderOk = $true; foreach ($t in $titles) { $ix = $content.IndexOf($t, $pos + 1, [StringComparison]::Ordinal); if ($ix -lt 0) { $orderOk = $false; break }; $pos = $ix }
        $xmlOk = $false; $xmlTracks = 0
        try { $settings = New-Object Xml.XmlReaderSettings; $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit; $xr = [Xml.XmlReader]::Create((New-Object IO.StringReader ([string](Get-Prop $rb.Data 'content' ''))), $settings); $doc = New-Object Xml.XmlDocument; $doc.Load($xr); $xr.Close(); $xmlTracks = @($doc.SelectNodes('/DJ_PLAYLISTS/COLLECTION/TRACK')).Count; $xmlOk = $true } catch { $xmlOk = $false }
        $exportOk = ($inc -eq @(Get-Prop $ed.Data 'tracks' @()).Count) -and ($skip -eq 0) -and $orderOk -and $xmlOk -and ($xmlTracks -eq $inc)
        Add-Result "export: set $($it.Scenario)/$($it.Config) M3U8 lists every track in order and the Rekordbox XML is well-formed" $exportOk "included $inc, skipped $skip, xml tracks $xmlTracks, order $orderOk"
        Write-TextFile (Join-Path $Dir ("exports\{0}-{1}.m3u8" -f $it.Scenario, $it.Config)) $content
        Write-TextFile (Join-Path $Dir ("exports\{0}-{1}.rekordbox.xml" -f $it.Scenario, $it.Config)) ([string](Get-Prop $rb.Data 'content' ''))
        $saved.Add([ordered]@{ scenario = $it.Scenario; config = $it.Config; setId = $id; savedEarlierThisPhase = $savedBefore; regenerationAtSaveEqualsPreview = $regenerationSame; savedEqualsPreview = $same
            savedBy = 'POST /sets/generate, then PUT /sets/{id}/tracks with the previewed track ids (origin manual-edit)'; productHealthScore = (Get-Prop $hl.Data 'score'); productFlags = ($flags -join ';'); exportOk = $exportOk })
        $savedBefore++
    }
    Write-TextFile (Join-Path $Dir 'exports\saved-sets.json') ($saved.ToArray() | ConvertTo-Json -Depth 6)
    $drift = @($saved | Where-Object { -not $_.regenerationAtSaveEqualsPreview }).Count
    Add-Note "save: regeneration at save time differed from the preview in $drift of $($saved.Count) sets (saving a set changes the history the next generation reads); each saved set was set to its previewed tracks, so exports and health describe the previews. Saved OFF and ON sets were created under different histories and are not compared with each other."
    $applied = @($items | Where-Object { $_.Config -eq 'on' -and [string]$_.CheckRow.rediscoveryStatus -eq 'applied' }).Count
    $informative = $applied -ge [int]$Scenarios.rediscovery.minimumScenariosApplied
    $changedN = @($cmp | Where-Object { $_.selectionDiffers }).Count; $discrN = @($cmp | Where-Object { $_.comparisonInformative }).Count
    return [pscustomobject]@{ Items = $items; Saved = $saved; Checks = $checks; AppliedScenarios = $applied; Informative = $informative; Library = $library; Comparison = $cmp.ToArray(); ChangedScenarios = $changedN; DiscriminatingScenarios = $discrN; UsageNeverUsed = $nNever; UsageUsedOnce = $nOnce; UsageHabitual = $nHabitual }
}

# ------------------------------------------------------------------------------------------------ rating aggregation (no services)
# defects.csv contract (docs\dj-acceptance.md): exactly these eight columns, six required fields, five accepted severities, an item that is blank
# (the whole run, counted for both configurations) or a label of the sealed key (set-N, case and surrounding spaces ignored). Anything else is a
# validation error: nothing is dropped silently and no threshold can be met while the file is invalid.
$script:DefectColumns = @('id', 'severity', 'item', 'position', 'description', 'evidence', 'steps', 'foundBy')
$script:DefectSeverities = @('critical (musical)', 'critical (technical)', 'major', 'minor', 'informational')
function Read-DefectRecords([string]$Path, [string[]]$Labels) {
    $errors = New-Object Collections.Generic.List[string]; $records = New-Object Collections.Generic.List[object]
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        $errors.Add('defects.csv is missing (every run writes it; an absent file is not "no defects")')
        return [pscustomobject]@{ Records = @(); Errors = $errors.ToArray() }
    }
    $required = @('id', 'severity', 'description', 'evidence', 'steps', 'foundBy')
    $labelLookup = @{}; foreach ($l in $Labels) { $labelLookup[([string]$l).Trim().ToLowerInvariant()] = [string]$l }
    $seenIds = @{}
    Add-Type -AssemblyName Microsoft.VisualBasic
    $parser = $null
    try {
        $parser = New-Object Microsoft.VisualBasic.FileIO.TextFieldParser($Path, (New-Object Text.UTF8Encoding $false))
        $parser.TextFieldType = [Microsoft.VisualBasic.FileIO.FieldType]::Delimited; $parser.SetDelimiters(','); $parser.HasFieldsEnclosedInQuotes = $true; $parser.TrimWhiteSpace = $false
        $header = $null
        while (-not $parser.EndOfData) {
            $line = [int]$parser.LineNumber; $fields = $parser.ReadFields()
            if ($null -eq $header) {
                $header = @($fields | ForEach-Object { ([string]$_).Trim() })
                if (-not [string]::Equals(($header -join ','), ($script:DefectColumns -join ','), [StringComparison]::Ordinal)) {
                    $hint = $(if (($header -join '') -match '[\x00-\x08\x0E-\x1F]') { ' (control characters in the header: save defects.csv as UTF-8, a BOM is allowed; UTF-16 and UTF-32 without a BOM cannot be read)' } else { '' })
                    $errors.Add("the header must be exactly: $($script:DefectColumns -join ',')$hint"); break
                }
                continue
            }
            if (@($fields).Count -ne $script:DefectColumns.Count) { $errors.Add("line ${line}: $(@($fields).Count) fields instead of $($script:DefectColumns.Count)"); continue }
            $rec = @{}; for ($i = 0; $i -lt $script:DefectColumns.Count; $i++) { $rec[$script:DefectColumns[$i]] = ([string]$fields[$i]).Trim() }
            $bad = $false
            foreach ($f in $required) { if (-not $rec[$f]) { $errors.Add("line ${line}: required field '$f' is blank"); $bad = $true } }
            $sev = (($rec['severity'] -replace '\s+', ' ').Trim()).ToLowerInvariant()
            $sevCanon = @($script:DefectSeverities | Where-Object { [string]::Equals($_, $sev, [StringComparison]::Ordinal) })
            if ($rec['severity'] -and $sevCanon.Count -ne 1) { $errors.Add("line ${line}: unknown severity '$($rec['severity'].Substring(0, [Math]::Min(40, $rec['severity'].Length)))' (accepted: $($script:DefectSeverities -join ', '))"); $bad = $true }
            $item = ''
            if ($rec['item']) {
                $key = $rec['item'].ToLowerInvariant()
                if ($labelLookup.ContainsKey($key) -and [string]::Equals($labelLookup[$key], $rec['item'], [StringComparison]::OrdinalIgnoreCase)) { $item = $labelLookup[$key] }
                else { $errors.Add("line ${line}: unknown item '$($rec['item'].Substring(0, [Math]::Min(40, $rec['item'].Length)))' (accepted: blank, or $(($Labels | Sort-Object) -join ', '))"); $bad = $true }
            }
            if ($rec['id']) {
                $idKey = $rec['id'].ToLowerInvariant()
                if ($seenIds.ContainsKey($idKey)) { $errors.Add("line ${line}: duplicate defect id '$($rec['id'].Substring(0, [Math]::Min(40, $rec['id'].Length)))' (first used on line $($seenIds[$idKey]))"); $bad = $true } else { $seenIds[$idKey] = $line }
            }
            if (-not $bad) { $records.Add([pscustomobject]@{ id = $rec['id']; severity = [string]$sevCanon[0]; item = $item; line = $line }) }
        }
        if ($null -eq $header) { $errors.Add('defects.csv is empty (it needs at least the header row)') }
    }
    catch [Microsoft.VisualBasic.FileIO.MalformedLineException] { $errors.Add("malformed CSV near line $($_.Exception.LineNumber)") }
    catch { $errors.Add("defects.csv could not be read: $($_.Exception.Message)") }
    finally { if ($null -ne $parser) { $parser.Dispose() } }
    return [pscustomobject]@{ Records = $records.ToArray(); Errors = $errors.ToArray() }
}
function Get-Mean([double[]]$v) { if ($v.Count -eq 0) { return $null }; return [Math]::Round((($v | Measure-Object -Average).Average), 4) }
function Invoke-Aggregate([string]$RunFolder) {
    $keyFile = Join-Path $RunFolder 'blinding\key.json'
    if (-not (Test-Path -LiteralPath $keyFile)) { Stop-Acceptance 'blinding\key.json not found in the run folder' }
    $key = (Get-Content -LiteralPath $keyFile -Raw) | ConvertFrom-Json
    $runJson = Join-Path $RunFolder 'run.json'; $run = $null; if (Test-Path -LiteralPath $runJson) { $run = (Get-Content -LiteralPath $runJson -Raw) | ConvertFrom-Json }
    $dims = @('Track selection', 'Transition compatibility', 'Energy progression', 'Musical coherence', 'Constraint adherence', 'Overall usability')
    $scores = @{}     # label -> rater -> dimension -> score
    foreach ($f in @(Get-ChildItem -LiteralPath (Join-Path $RunFolder 'forms') -Filter 'rater-*-set-*.csv')) {
        foreach ($r in @(Import-Csv -LiteralPath $f.FullName)) {
            if (-not [string]$r.score.Trim()) { Stop-Acceptance "form $($f.Name): the score for $($r.dimension) is empty" }
            if ($r.score -notmatch '^[1-5]$') { Stop-Acceptance "form $($f.Name): $($r.dimension) must be an integer from 1 to 5" }
            if ($dims -notcontains [string]$r.dimension) { Stop-Acceptance "form $($f.Name): unknown dimension $($r.dimension)" }
            if (-not $scores.ContainsKey([string]$r.item)) { $scores[[string]$r.item] = @{} }
            if (-not $scores[[string]$r.item].ContainsKey([string]$r.raterId)) { $scores[[string]$r.item][[string]$r.raterId] = @{} }
            $scores[[string]$r.item][[string]$r.raterId][[string]$r.dimension] = [int]$r.score
        }
    }
    $rows = New-Object Collections.Generic.List[object]
    foreach ($it in @($key.items)) {
        $label = [string]$it.label
        if (-not $scores.ContainsKey($label)) { Stop-Acceptance "no completed form for $label" }
        $perRater = @(); foreach ($rater in $scores[$label].Keys) {
            if ($scores[$label][$rater].Count -ne 6) { Stop-Acceptance "rater $rater did not rate all six dimensions of $label" }
            $perRater += (Get-Mean ([double[]]@($scores[$label][$rater].Values)))
        }
        $dimMeans = @{}; foreach ($d in $dims) { $dimMeans[$d] = (Get-Mean ([double[]]@($scores[$label].Keys | ForEach-Object { $scores[$label][$_][$d] }))) }
        $rows.Add([pscustomobject]@{ Label = $label; Scenario = [string]$it.scenario; Config = [string]$it.rediscovery; Raters = $perRater.Count; Score = (Get-Mean ([double[]]$perRater)); Dim = $dimMeans })
    }
    $raterMin = ($rows | Measure-Object -Property Raters -Minimum).Minimum
    $defectCheck = Read-DefectRecords (Join-Path $RunFolder 'defects.csv') @($key.items | ForEach-Object { [string]$_.label })
    $defectsValid = (@($defectCheck.Errors).Count -eq 0)
    $defectStatus = $(if ($defectsValid) { 'passed' } else { 'FAILED' })
    $defects = @($defectCheck.Records)
    $crit = @($defects | Where-Object { $_.severity -like 'critical*' })
    $res = [ordered]@{}; $lines = New-Object Collections.Generic.List[string]
    $lines.Add('# Rating result (input to the owner''s G7 decision; this tool declares no gate)'); $lines.Add('')
    if (-not $defectsValid) {
        $lines.Add('## DEFECT VALIDATION FAILED: no threshold is evaluated'); $lines.Add('')
        $lines.Add('defects.csv cannot be evaluated safely, so every threshold below is reported as NOT met and the comparison as NOT EVALUATED. Fix the file and run -Aggregate again. The scores are shown for information only.')
        foreach ($e in @($defectCheck.Errors | Select-Object -First 20)) { $lines.Add("- $e") }
        if (@($defectCheck.Errors).Count -gt 20) { $lines.Add("- ... and $(@($defectCheck.Errors).Count - 20) more") }
        $lines.Add('')
    }
    $lines.Add("Raters per set: minimum $raterMin" + $(if ($raterMin -lt 2) { ' - PROVISIONAL: a single rater is provisional local evidence only' } else { '' }))
    foreach ($cfg in @('off', 'on')) {
        $set = @($rows | Where-Object { $_.Config -eq $cfg })
        $mean = Get-Mean ([double[]]@($set | ForEach-Object { $_.Score }))
        $floor = @($set | Where-Object { $_.Score -lt 3.5 })
        $labels = @($set | ForEach-Object { $_.Label })
        $critCfg = @($crit | Where-Object { -not ([string]$_.item).Trim() -or ([string]$_.item) -in $labels })      # a defect without an item counts for both configurations
        $distinct = @($set | ForEach-Object { $_.Scenario } | Select-Object -Unique).Count
        $pass = ($distinct -ge 3) -and ($mean -ge 4.0) -and ($floor.Count -eq 0) -and ($critCfg.Count -eq 0) -and $defectsValid
        $res[$cfg] = [ordered]@{ distinctScenarios = $distinct; sets = $set.Count; mean = $mean; setsBelow35 = $floor.Count; criticalDefects = $critCfg.Count; defectValidation = $defectStatus; thresholdsMet = $pass; note = 'an input to the owner''s decision; this tool declares no gate' }
        $lines.Add(''); $lines.Add("## Rediscovery $($cfg.ToUpper())"); $lines.Add("sets: $($set.Count); overall mean: $mean (needs >= 4.0); sets below 3.5: $($floor.Count); critical defects: $($critCfg.Count); thresholds met: $pass")
        foreach ($s in ($set | Sort-Object Scenario)) { $lines.Add("- scenario $($s.Scenario) ($($s.Label)): $($s.Score)") }
        foreach ($d in $dims) { $dm = Get-Mean ([double[]]@($set | ForEach-Object { $_.Dim[$d] })); if ($dm -lt 3.5) { $lines.Add("- WARNING (diagnostic, not a hard gate): dimension '$d' mean $dm is below 3.5") } }
    }
    $diffs = @(); foreach ($sc in @($rows | ForEach-Object { $_.Scenario } | Select-Object -Unique)) {
        $o = @($rows | Where-Object { $_.Scenario -eq $sc -and $_.Config -eq 'off' })[0]; $n = @($rows | Where-Object { $_.Scenario -eq $sc -and $_.Config -eq 'on' })[0]
        if ($o -and $n) { $diffs += [pscustomobject]@{ Scenario = $sc; D = [Math]::Round($n.Score - $o.Score, 4) } }
    }
    $meanD = Get-Mean ([double[]]@($diffs | ForEach-Object { $_.D })); $worst = ($diffs | Measure-Object -Property D -Minimum).Minimum
    $newCrit = 0      # critical defects in an ON item of a scenario whose OFF item has fewer of them (a defect without an item counts for both and is never new)
    foreach ($sc in @($rows | ForEach-Object { $_.Scenario } | Select-Object -Unique)) {
        $offLabel = @($rows | Where-Object { $_.Scenario -eq $sc -and $_.Config -eq 'off' } | ForEach-Object { $_.Label }); $onLabel = @($rows | Where-Object { $_.Scenario -eq $sc -and $_.Config -eq 'on' } | ForEach-Object { $_.Label })
        $offC = @($crit | Where-Object { ([string]$_.item) -in $offLabel }).Count; $onC = @($crit | Where-Object { ([string]$_.item) -in $onLabel }).Count
        if ($onC -gt $offC) { $newCrit += ($onC - $offC) }
    }
    $onCrit = $newCrit
    $informative = $false; $applied = $null          # without run.json the applicability of Rediscovery is unknown, so the comparison is not informative
    if ($null -ne $run) { $applied = [int](Get-Prop $run 'rediscoveryAppliedScenarios' 0); $informative = $applied -ge 2 }
    $nonInf = ($meanD -ge -0.25) -and ($worst -ge -0.5) -and ($onCrit -eq 0) -and $defectsValid
    $lines.Add(''); $lines.Add('## Rediscovery comparison (ON minus OFF)')
    foreach ($d in $diffs) { $lines.Add("- scenario $($d.Scenario): $($d.D)") }
    $lines.Add("mean difference: $meanD (needs >= -0.25); worst scenario: $worst (needs >= -0.5); new critical defects in ON: $onCrit (the ON thresholds above also require none at all)")
    $verdict = $(if (-not $defectsValid) { 'NOT EVALUATED (defects.csv failed validation)' } elseif (-not $informative) { 'NOT INFORMATIVE (Rediscovery was applied in fewer than two scenarios)' } elseif ($nonInf) { 'non-inferiority rule met' } else { 'non-inferiority rule NOT met' })
    $lines.Add("comparison verdict: $verdict")
    $changedScen = $null; if ($null -ne $run) { $changedScen = Get-Prop $run 'rediscoveryChangedScenarios' }
    if ($null -ne $changedScen) { $lines.Add("diagnostic: Rediscovery changed the selection in $changedScen of 3 scenarios; where ON and OFF are the same tracks, their ratings are one piece of evidence, not two") }
    $lines.Add(''); $lines.Add('Technical checks and musical ratings are separate results. Gate G7 is declared only by the owner after Part B (human listening) with accepted results.')
    $res['comparison'] = [ordered]@{ meanDifference = $meanD; worstScenario = $worst; informative = $informative; nonInferiorityMet = $nonInf; verdict = $verdict; selectionChangedScenarios = $changedScen }
    Write-TextFile (Join-Path $RunFolder 'result.md') ($lines -join "`n")
    $res['defects'] = [ordered]@{ validation = $defectStatus; errors = @($defectCheck.Errors | Select-Object -First 50); recordsEvaluated = @($defects).Count }
    Write-TextFile (Join-Path $RunFolder 'result.json') ($res | ConvertTo-Json -Depth 8)
    if (-not $defectsValid) { Stop-Acceptance "defects.csv failed validation ($(@($defectCheck.Errors).Count) problem(s); first: $(@($defectCheck.Errors)[0])); result.md and result.json were written and show no passing result" }
    return $res
}

# ------------------------------------------------------------------------------------------------ evidence
function Write-EvidenceManifest([string]$Dir, $Info) {
    Write-TextFile (Join-Path $Dir 'manifest.json') ($Info | ConvertTo-Json -Depth 10)
}
function Write-Sha256Sums([string]$Dir) {
    $lines = foreach ($f in (Get-ChildItem -LiteralPath $Dir -Recurse -File | Where-Object { $_.Name -ne 'SHA256SUMS' } | Sort-Object FullName)) {
        '{0} *{1}' -f (Get-Sha256File $f.FullName), $f.FullName.Substring($Dir.Length + 1).Replace('\', '/')
    }
    Write-TextFile (Join-Path $Dir 'SHA256SUMS') (@($lines) -join "`n")
}
function Assert-EvidenceClean([string]$Dir) {
    foreach ($f in (Get-ChildItem -LiteralPath $Dir -Recurse -File)) {
        $t = [IO.File]::ReadAllText($f.FullName)
        foreach ($s in $script:Secrets) { if ($s -and $t.Contains($s)) { Stop-Acceptance "SAFETY: a secret value appears in $($f.Name)" } }
        if ($f.Name -ne 'report.md' -and $t -match '(?i)password\s*=') { Stop-Acceptance "SAFETY: a connection-string password pattern appears in $($f.Name)" }
        if ($t -match '(?i)\bbearer\s+[a-z0-9\-_\.]{20,}') { Stop-Acceptance "SAFETY: an access token pattern appears in $($f.Name)" }
    }
}
function New-RunId { return [Guid]::NewGuid().ToString('N').Substring(0, 8) }
function Assert-EvidenceRoot([string]$Root) {
    if (-not $Root) { Stop-Acceptance '-EvidenceRoot is required' }
    $full = [IO.Path]::GetFullPath($Root)
    if (Test-InsideGitRepository $full) { Stop-Acceptance 'the evidence root lies inside a Git repository' }
    return $full
}
function Get-ReportText($Info, $Outcome, [object[]]$Results) {
    $l = New-Object Collections.Generic.List[string]
    $l.Add("# DJ acceptance kit run $($Info.runId) (technical acceptance, task MP-REL-007 Part A)"); $l.Add('')
    $l.Add('**Gate G7 (musical quality) is NOT evaluated and NOT passed by this run.** Metadata-only checks prove constraint adherence, determinism and export validity; they never prove musical quality. G4 and G6 are separate open gates.'); $l.Add('')
    $l.Add("Library: $($Info.library.source); rows $($Info.library.rows); SHA-256 $($Info.library.sha256)")
    $l.Add("Rediscovery applied (ON) in $($Outcome.AppliedScenarios) of 3 scenarios; comparison informative (owner rule: applied in at least two): $($Outcome.Informative)")
    $l.Add("Rediscovery selection differed from OFF in $($Outcome.ChangedScenarios) of 3 scenarios; the preference had a strict subset to discriminate in $($Outcome.DiscriminatingScenarios) of 3. Applied does not mean changed."); $l.Add('')
    $l.Add('| scenario | config | tracks | duration s | in 45-60 min | health | Rediscovery |'); $l.Add('| --- | --- | --- | --- | --- | --- | --- |')
    foreach ($c in $Outcome.Checks) { $l.Add("| $($c.scenario) | $($c.config) | $($c.tracks) | $($c.durationSeconds) | $($c.durationInWindow) | $($c.healthScore) | $($c.rediscoveryStatus) $($c.rediscoveryReason) |") }
    $l.Add(''); $l.Add('## Rediscovery effectiveness (ON compared with OFF, same history)')
    $l.Add('| scenario | eligible | matching | strict subset | status | selection differs | positions differing | only in OFF | only in ON | health OFF/ON | informative |'); $l.Add('| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |')
    foreach ($c in $Outcome.Comparison) { $l.Add("| $($c.scenario) | $($c.eligibleCandidates) | $($c.rediscoveryMatching) | $($c.matchingIsStrictSubset) | $($c.rediscoveryStatus) | $($c.selectionDiffers) | $($c.positionsDiffering) | $($c.tracksOnlyInOff) | $($c.tracksOnlyInOn) | $($c.healthOff)/$($c.healthOn) | $($c.comparisonInformative) |") }
    $l.Add(''); $l.Add('The ON/OFF contrast is constructed by the history seed (the OFF picks are the habitual tracks, saved twice). It shows that Rediscovery can change a selection under controlled conditions, not what it does under natural DJ usage and not that ON is musically better.')
    $l.Add(''); $l.Add("History usage read back from the API: never used $($Outcome.UsageNeverUsed), used once $($Outcome.UsageUsedOnce), habitually reused $($Outcome.UsageHabitual) tracks.")
    $l.Add(''); $l.Add('## Notes (information, not checks)')
    foreach ($n in $script:Notes) { $l.Add("- $n") }
    $l.Add(''); $l.Add('## Checks')
    foreach ($r in $Results) { $l.Add("- $(if ($r.Ok) { 'PASS' } else { 'FAIL' }) $($r.Name)$(if ($r.Detail) { ' (' + $r.Detail + ')' })") }
    $l.Add(''); $l.Add('Next: Part B (human listening with explicitly licensed audio, blind, full sets, target two raters). Ratings are aggregated with `-Aggregate <run folder>`.')
    return ($l -join "`n")
}

function Invoke-LiveRun {
    if (-not $EvidenceRoot) { Stop-Acceptance '-EvidenceRoot is required' }
    $evRoot = Assert-EvidenceRoot $EvidenceRoot
    Test-LibraryRules $LibraryXml $LicenseManifest $PersonalLibraryAuthorization
    $api = $null; if (-not [Uri]::TryCreate($ApiUrl, [UriKind]::Absolute, [ref]$api) -or $api.Scheme -ne 'http' -or @('localhost', '127.0.0.1') -notcontains $api.Host) { Stop-Acceptance '-ApiUrl must be an http address on localhost or 127.0.0.1' }
    $script:ApiBase = $ApiUrl.TrimEnd('/')
    [Net.WebRequest]::DefaultWebProxy = $null          # loopback calls never go through a system proxy
    if (-not $ClusterParent -or -not (Test-Path -LiteralPath $ClusterParent -PathType Container)) { Stop-Acceptance '-ClusterParent must be an existing folder' }
    if (Test-InsideGitRepository $ClusterParent) { Stop-Acceptance 'the cluster parent lies inside a Git repository' }
    $scenFile = $(if ($ScenariosFile) { $ScenariosFile } else { Join-Path $script:Repository 'samples\dj-acceptance\scenarios.json' })
    $scen = Read-Scenarios $scenFile
    if ($LibraryXml) { $libraryText = [IO.File]::ReadAllText([IO.Path]::GetFullPath($LibraryXml)); $source = 'supplied Rekordbox collection (licence manifest or authorization checked)' }
    else { $lib = New-SyntheticLibrary $scen; $libraryText = $lib.Xml; $source = 'synthetic metadata, seed 20261222'; if ($lib.Sha256 -ne $script:ExpectedDatasetSha256) { Stop-Acceptance 'the synthetic dataset hash differs from the expected one (generator changed)' } }
    $rowCount = @(Read-RekordboxRows $libraryText).Count
    if ($rowCount -lt 1) { Stop-Acceptance 'the library has no rows' }
    # one run per checkout at a time: the lock disappears with the process, even after a crash
    $localDir = Join-Path $script:Repository '.local'; [void][IO.Directory]::CreateDirectory($localDir)
    $lock = $null
    try { $lock = New-Object IO.FileStream((Join-Path $localDir 'dj-acceptance.lock'), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose) }
    catch { Stop-Acceptance 'another acceptance run holds .local\dj-acceptance.lock in this checkout; nothing was started' }
    try {
        $state = Join-Path $localDir 'start-local.state'
        if (Test-Path -LiteralPath $state) { Stop-Acceptance "$state exists: run Start-Local.ps1 -Stop in this checkout first (this script never stops an API it did not start)" }
        if (@([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object { $_.Port -eq $api.Port }).Count) { Stop-Acceptance "port $($api.Port) is already in use; it is never reused or stopped" }
        [void](Clear-InheritedEnvironment)
        $runId = New-RunId
        $dir = Join-Path $evRoot "dj-acceptance-$runId"
        if (Test-Path -LiteralPath $dir) { Stop-Acceptance 'the evidence folder already exists' }
        [void][IO.Directory]::CreateDirectory($dir)
        $script:EvidenceDir = $dir; $script:StartLocalInfo = $null
        $holder = @{ Cluster = $null }; $startLocalCalled = $false; $outcome = $null; $cleanup = $null; $failed = $false; $apiStopped = $true
        $info = [ordered]@{ runId = $runId; started = (Get-Date).ToUniversalTime().ToString('o'); task = 'MP-REL-007'; g7 = 'not evaluated; this run never passes G7'
            library = [ordered]@{ source = $source; rows = $rowCount; sha256 = (Get-Sha256Text $libraryText) }; scenariosSha256 = (Get-Sha256File $scenFile); scriptSha256 = (Get-Sha256File $PSCommandPath)
            tools = [ordered]@{ powershell = $PSVersionTable.PSVersion.ToString() } }
        try {
            $info.backendCommit = ((Invoke-External 'git' @('-C', $script:Repository, 'rev-parse', 'HEAD') -AllowFailure).Text.Trim())
            $info.tools.dotnet = ((Invoke-External 'dotnet' @('--version') -AllowFailure).Text.Trim())
            $cluster = New-DisposableCluster $runId $ClusterParent $PostgresBin $api.Port $holder
            $info['cluster'] = [ordered]@{ name = $cluster.ClusterName; folder = "mpdj-$runId"; port = $cluster.Port; database = $cluster.Database; user = $cluster.User; systemIdentifier = $cluster.SystemIdentifier; postgres = $cluster.Version; ownerMarker = "mpdj|$runId"; loopbackOnly = $true }
            $startLocalCalled = $true; $apiStopped = $false
            [void](Start-AcceptanceApi $cluster $ApiUrl)
            Assert-Cluster $cluster
            $outcome = Invoke-AcceptancePipeline $scen $libraryText $info.library.sha256 $dir $Raters
            $info['rediscoveryAppliedScenarios'] = $outcome.AppliedScenarios
            Write-TextFile (Join-Path $dir 'run.json') ([ordered]@{ rediscoveryAppliedScenarios = $outcome.AppliedScenarios; rediscoveryChangedScenarios = $outcome.ChangedScenarios; rediscoveryDiscriminatingScenarios = $outcome.DiscriminatingScenarios; informative = $outcome.Informative } | ConvertTo-Json)
        } catch { $failed = $true; Add-Result 'the run completed' $false $_.Exception.Message }
        finally {
            # every cleanup step is independent: one failing step never skips the next, and a failure is recorded, not hidden
            if ($startLocalCalled -and (Test-Path -LiteralPath $state)) {      # the state file was absent before the run and the lock excludes other runs, so it belongs to this run's Start-Local call
                try { $r = Stop-AcceptanceApi; $apiStopped = (($r.Exit -eq 0) -and -not (Test-Path -LiteralPath $state)) } catch { $apiStopped = $false }
                Add-Result 'cleanup: the API started by this run was stopped' $apiStopped
            } else { $apiStopped = $true }
            Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
            $cl = $holder.Cluster
            if ($null -ne $cl) {
                try {
                    if ($failed -and (Test-Path -LiteralPath (Join-Path $cl.Root 'postgres.log'))) {      # the server log is deleted with the folder: keep a bounded, sanitised tail of a failed run
                        Write-TextFile (Join-Path $dir 'diagnostics\postgres-log-tail.txt') (Hide-Secret ((Get-Content -LiteralPath (Join-Path $cl.Root 'postgres.log') -Tail 100) -join "`n"))
                    }
                } catch { Add-Result 'cleanup: the server log tail could not be kept' $false $_.Exception.Message }
                try {
                    if ($apiStopped) { $cleanup = Remove-DisposableCluster $cl $ClusterParent }
                    else { $cleanup = [ordered]@{ runId = $runId; root = $cl.Root; serverStopped = $false; deleted = $false; note = 'the API did not stop, so the cluster is kept: run scripts\Start-Local.ps1 -Stop, then pg_ctl -D <root>\data -m fast stop, then delete the folder named in root' } }
                } catch { $cleanup = [ordered]@{ runId = $runId; root = $cl.Root; serverStopped = $false; deleted = $false; note = "cleanup failed: $($_.Exception.Message)" } }
                Add-Result 'cleanup: only the run-owned cluster folder was deleted' ([bool]$cleanup.deleted) $cleanup.note
            }
            Remove-Item Env:PGPASSFILE -ErrorAction SilentlyContinue
        }
        if ($null -ne $script:StartLocalInfo) { $info['startLocal'] = $script:StartLocalInfo }
        $info['finished'] = (Get-Date).ToUniversalTime().ToString('o')
        $info['apiCalls'] = $script:Calls.ToArray()
        Write-EvidenceManifest $dir $info
        if ($null -ne $cleanup) { Write-TextFile (Join-Path $dir 'cleanup.json') ($cleanup | ConvertTo-Json) }
        if ($null -ne $outcome) { Write-TextFile (Join-Path $dir 'report.md') (Get-ReportText $info $outcome $script:Results.ToArray()) }
        Assert-EvidenceClean $dir
        Write-Sha256Sums $dir
        $bad = @($script:Results | Where-Object { -not $_.Ok }).Count
        Say "evidence: $dir"
        Say "result: $(@($script:Results | Where-Object { $_.Ok }).Count) passed, $bad failed (technical acceptance only; G7 not evaluated)"
        $script:LiveExit = $(if ($failed -or $bad -gt 0) { 1 } else { 0 })
    }
    finally { if ($null -ne $lock) { $lock.Dispose() } }
}

# ------------------------------------------------------------------------------------------------ self-test (no process, no network, no database)
function Invoke-SelfTest {
    $root = Assert-EvidenceRoot $EvidenceRoot
    if (Test-Path -LiteralPath $root) { Stop-Acceptance 'the self-test scratch folder must not exist yet' }
    [void][IO.Directory]::CreateDirectory($root)
    function T([string]$name, [bool]$cond, [string]$detail = '') { if ($cond) { $script:stOk++ } else { $script:stBad++ }; Say ("{0} {1}{2}" -f $(if ($cond) { 'PASS' } else { 'FAIL' }), $name, $(if ($detail) { " :: $detail" } else { '' })) }
    function Refused([string]$name, [scriptblock]$code, [string]$pattern) { $m = ''; try { $null = & $code } catch { $m = $_.Exception.Message }; T $name ($m -match '^REFUSED' -and $m -match $pattern) $m }
    $script:stOk = 0; $script:stBad = 0
    $scenFile = $(if ($ScenariosFile) { $ScenariosFile } else { Join-Path $script:Repository 'samples\dj-acceptance\scenarios.json' })
    $scen = Read-Scenarios $scenFile
    T 'scenarios: schema, seed, ids, durations, overshoot rule, curves, territory valid' $true
    $badId = Join-Path $root 'bad-id.json'; Write-TextFile $badId ((Get-Content -LiteralPath $scenFile -Raw) -replace '"id": "A"', '"id": "..\\x"')
    Refused 'scenarios: an id that could escape the evidence folder is refused' { Read-Scenarios $badId } 'letters or digits'
    $longReq = Join-Path $root 'long.json'; Write-TextFile $longReq ((Get-Content -LiteralPath $scenFile -Raw) -replace '"durationSeconds": 3300,\r?\n\s+"minBpm": 126', "`"durationSeconds`": 3600,`n        `"minBpm`": 126")
    $longHist = Join-Path $root 'long-history.json'; Write-TextFile $longHist ((Get-Content -LiteralPath $scenFile -Raw) -replace '"durationSeconds": 3300, "minBpm": 126', '"durationSeconds": 3600, "minBpm": 126')
    Refused 'scenarios: a scenario request that can end beyond 60 minutes is refused' { Read-Scenarios $longReq } 'scenario C: the request plus'
    Refused 'scenarios: a history set that can end beyond 60 minutes is refused' { Read-Scenarios $longHist } 'a history set'
    $oneSave = Join-Path $root 'one-save.json'; Write-TextFile $oneSave ((Get-Content -LiteralPath $scenFile -Raw) -replace '"scenario": "A", "saves": 2', '"scenario": "A", "saves": 1')
    Refused 'scenarios: a habitual history set that is saved only once is refused (one saved set is only underused)' { Read-Scenarios $oneSave } 'at least twice'
    $badKind = Join-Path $root 'bad-kind.json'; Write-TextFile $badKind ((Get-Content -LiteralPath $scenFile -Raw) -replace '"kind": "habitual", "scenario": "B"', '"kind": "mystery", "scenario": "B"')
    Refused 'scenarios: an unknown history set kind is refused' { Read-Scenarios $badKind } 'unknown history set kind'
    $badScen = Join-Path $root 'bad-scen.json'; Write-TextFile $badScen ((Get-Content -LiteralPath $scenFile -Raw) -replace '"kind": "habitual", "scenario": "C"', '"kind": "habitual", "scenario": "Z"')
    Refused 'scenarios: a habitual history set naming an unknown scenario is refused' { Read-Scenarios $badScen } 'unknown scenario'
    T 'scenarios: the seed has habitual, once-used and never-used levels (3 habitual sets saved twice, 12 once-used sets)' (@($scen.historySeed.sets | Where-Object { $_.kind -eq 'habitual' -and [int]$_.saves -eq 2 }).Count -eq 3 -and @($scen.historySeed.sets | Where-Object { $_.kind -eq 'once' }).Count -eq 12)
    $lib1 = New-SyntheticLibrary $scen; $lib2 = New-SyntheticLibrary $scen
    T 'dataset: deterministic (two generations are identical)' ($lib1.Sha256 -eq $lib2.Sha256) $lib1.Sha256
    T 'dataset: expected hash' ($lib1.Sha256 -eq $script:ExpectedDatasetSha256) "actual $($lib1.Sha256)"
    $xrows = @(Read-RekordboxRows $lib1.Xml)
    T 'dataset: 364 tracks, 360 unique and 4 duplicates' ($xrows.Count -eq 364 -and $lib1.Unique -eq 360 -and @($xrows | ForEach-Object { Get-TrackKey $_ } | Select-Object -Unique).Count -eq 360)
    T 'dataset: 12 tracks without key and 12 without energy' (@($xrows | Where-Object { -not $_.tonality }).Count -ge 12 -and @($xrows | Where-Object { -not $_.comments }).Count -ge 12)
    T 'dataset: every track has an invented file location and a duration of 240 to 300 s' (@($xrows | Where-Object { $_.location -notlike 'file://localhost/synthetic-acceptance/*' }).Count -eq 0 -and @($lib1.Rows | Where-Object { $_.durationSeconds -lt 240 -or $_.durationSeconds -gt 300 }).Count -eq 0)
    T 'dataset: Rekordbox import limits (5000 tracks, 16 MiB)' ($xrows.Count -le 5000 -and $lib1.Xml.Length -lt 16777216) "$($lib1.Xml.Length) characters"
    T 'dataset: three genres of 120 unique records' ((@($lib1.Rows | Select-Object -First 360 | Group-Object { $_.genre } | Where-Object { $_.Count -eq 120 })).Count -eq 3)
    T 'dataset: no credentials, personal paths or real names' ($lib1.Xml -notmatch '(?i)password|[a-z]:\\|\\users\\' -and $lib1.Xml -match 'Synthetic Artist')
    $dtdRefused = $false; try { [void](Read-RekordboxRows '<!DOCTYPE x [<!ENTITY a "b">]><DJ_PLAYLISTS><COLLECTION/></DJ_PLAYLISTS>') } catch { $dtdRefused = $true }
    T 'dataset: an XML library with a DTD is rejected by the parser' $dtdRefused
    $off = ConvertTo-Requirements $scen.scenarios[0].requirements $false $scen; $on = ConvertTo-Requirements $scen.scenarios[0].requirements $true $scen
    Assert-PairDiffersOnlyByRediscovery $off $on; T 'pair: OFF and ON differ only by the rediscovery member' $true
    $on2 = ConvertTo-Requirements $scen.scenarios[0].requirements $true $scen; $on2['minBpm'] = 119
    Refused 'pair: a changed BPM in the ON request is refused' { Assert-PairDiffersOnlyByRediscovery $off $on2 } 'more than'
    T 'transition arithmetic: Camelot relations' ((Get-CamelotRelation '8A' '8A') -eq 'same' -and (Get-CamelotRelation '8A' '9A') -eq 'adjacent' -and (Get-CamelotRelation '12B' '1B') -eq 'adjacent' -and (Get-CamelotRelation '8A' '8B') -eq 'relative' -and (Get-CamelotRelation '8A' '3B') -eq 'distant' -and (Get-CamelotRelation '' '3B') -eq 'unknown')
    # safety guards
    $env:PGDJACCTEST = 'x'; $env:ConnectionStrings__DjaccTest = 'x'; $env:MIXPILOT_DJACCTEST = 'x'; $env:CUSTOMCONNSTR_DjaccTest = 'x'; $env:DJACC_KEEP = 'keep'
    $removedEnv = @(Clear-InheritedEnvironment)
    T 'safety: inherited PG*, ConnectionStrings__*, MIXPILOT_* and CUSTOMCONNSTR_* variables are removed, unrelated variables are kept' (-not $env:PGDJACCTEST -and -not $env:ConnectionStrings__DjaccTest -and -not $env:MIXPILOT_DJACCTEST -and -not $env:CUSTOMCONNSTR_DjaccTest -and $env:DJACC_KEEP -eq 'keep' -and $removedEnv.Count -ge 4) ($removedEnv -join ',')
    Remove-Item Env:DJACC_KEEP -ErrorAction SilentlyContinue
    $sp = Join-Path $root 'cluster-parent'; [void][IO.Directory]::CreateDirectory($sp)
    Refused 'safety: port 5432 is refused' { Test-ClusterPlan (Join-Path $sp 'mpdj-aaaaaaaa') 5432 'djacc_aaaaaaaa' '127.0.0.1' 5290 } '5432'
    Refused 'safety: the API port is refused for the database' { Test-ClusterPlan (Join-Path $sp 'mpdj-aaaaaaaa') 5290 'djacc_aaaaaaaa' '127.0.0.1' 5290 } 'collides'
    Refused 'safety: a database named mixpilot is refused' { Test-ClusterPlan (Join-Path $sp 'mpdj-aaaaaaaa') 55001 'mixpilot' '127.0.0.1' 5290 } 'never mixpilot'
    Refused 'safety: a database name without the run pattern is refused' { Test-ClusterPlan (Join-Path $sp 'mpdj-aaaaaaaa') 55001 'other_db' '127.0.0.1' 5290 } 'djacc_'
    Refused 'safety: localhost as host is refused' { Test-ClusterPlan (Join-Path $sp 'mpdj-aaaaaaaa') 55001 'djacc_aaaaaaaa' 'localhost' 5290 } '127\.0\.0\.1'
    [void][IO.Directory]::CreateDirectory((Join-Path $sp 'mpdj-bbbbbbbb'))
    Refused 'safety: a pre-existing folder is never reused' { Test-ClusterPlan (Join-Path $sp 'mpdj-bbbbbbbb') 55001 'djacc_bbbbbbbb' '127.0.0.1' 5290 } 'already exists'
    T 'safety: a folder without marker is not owned' ((Test-OwnedRoot (Join-Path $sp 'mpdj-bbbbbbbb') $sp 'bbbbbbbb') -match 'marker is missing')
    [IO.File]::WriteAllText((Join-Path $sp 'mpdj-bbbbbbbb\owner.marker'), "mpdj|cccccccc`n")
    T 'safety: a marker naming another run is not owned' ((Test-OwnedRoot (Join-Path $sp 'mpdj-bbbbbbbb') $sp 'bbbbbbbb') -match 'does not name this run')
    T 'safety: a path that only resembles a run folder is not owned' ((Test-OwnedRoot (Join-Path $sp 'mpdj-bbbbbbbb') $sp 'zzzzzzzz') -match 'not <parent>')
    [IO.File]::WriteAllText((Join-Path $sp 'mpdj-bbbbbbbb\owner.marker'), "mpdj|bbbbbbbb`n")
    T 'safety: marker and name match -> owned' ($null -eq (Test-OwnedRoot (Join-Path $sp 'mpdj-bbbbbbbb') $sp 'bbbbbbbb'))
    # junctions: one inside the root, and the root itself (created and removed inside the scratch folder only)
    $victim = Join-Path $root 'victim'; [void][IO.Directory]::CreateDirectory($victim); [IO.File]::WriteAllText((Join-Path $victim 'precious.txt'), 'x')
    [void](& cmd.exe /c mklink /J (Join-Path $sp 'mpdj-bbbbbbbb\link') $victim)
    T 'safety: a junction inside the root makes it not owned' ((Test-OwnedRoot (Join-Path $sp 'mpdj-bbbbbbbb') $sp 'bbbbbbbb') -match 'junction')
    [IO.Directory]::Delete((Join-Path $sp 'mpdj-bbbbbbbb\link'))
    [IO.File]::WriteAllText((Join-Path $victim 'owner.marker'), "mpdj|jjjjjjjj`n")
    [void](& cmd.exe /c mklink /J (Join-Path $sp 'mpdj-jjjjjjjj') $victim)
    T 'safety: a root that is itself a junction is not owned (the target is never deleted)' ((Test-OwnedRoot (Join-Path $sp 'mpdj-jjjjjjjj') $sp 'jjjjjjjj') -match 'itself is a junction')
    [IO.Directory]::Delete((Join-Path $sp 'mpdj-jjjjjjjj'))
    T 'safety: the junction target and its files are intact' (Test-Path -LiteralPath (Join-Path $victim 'precious.txt'))
    [void][IO.Directory]::CreateDirectory((Join-Path $root 'fakerepo\.git')); [void][IO.Directory]::CreateDirectory((Join-Path $root 'fakerepo\sub'))
    Refused 'safety: an evidence root inside a Git repository is refused' { Assert-EvidenceRoot (Join-Path $root 'fakerepo\sub') } 'Git repository'
    Refused 'safety: a cluster root inside a Git repository is refused' { Test-ClusterPlan (Join-Path $root 'fakerepo\sub\mpdj-ffffffff') 55001 'djacc_ffffffff' '127.0.0.1' 5290 } 'Git repository'
    # the live entry point refuses before it creates anything
    $save = @{ E = $script:EvidenceRoot; C = $script:ClusterParent; U = $script:ApiUrl; X = $script:LibraryXml }
    $script:LibraryXml = $null
    $script:EvidenceRoot = Join-Path $root 'fakerepo\sub'; Refused 'live: an evidence root inside a Git repository is refused before anything starts' { Invoke-LiveRun } 'Git repository'
    $script:EvidenceRoot = Join-Path $root 'live-evidence'; $script:ClusterParent = Join-Path $root 'no-such-parent'; $script:ApiUrl = 'http://localhost:5290'
    Refused 'live: a missing cluster parent is refused' { Invoke-LiveRun } 'existing folder'
    $script:ClusterParent = Join-Path $root 'fakerepo\sub'
    Refused 'live: a cluster parent inside a Git repository is refused' { Invoke-LiveRun } 'Git repository'
    $script:ClusterParent = $sp; $script:ApiUrl = 'http://example.org:5290'
    Refused 'live: a non-loopback API address is refused' { Invoke-LiveRun } 'localhost'
    T 'live: nothing was created by the refused runs' (-not (Test-Path -LiteralPath (Join-Path $root 'live-evidence')))
    $script:EvidenceRoot = $save.E; $script:ClusterParent = $save.C; $script:ApiUrl = $save.U; $script:LibraryXml = $save.X
    # cluster sequencing with a mocked external layer (no process is started)
    $calls = New-Object Collections.Generic.List[string]
    $script:MockFailStop = $false; $script:MockKeepPid = $false; $script:MockFailStart = $false; $script:MockIdentifier = '7123456789012345678'
    $script:ExternalHook = {
        param($exe, $argv)
        $name = [IO.Path]::GetFileName($exe).ToLowerInvariant(); $calls.Add("$name $($argv -join ' ')")
        switch ($name) {
            'pg_ctl.exe' {
                if ($argv -contains '--version') { return [pscustomobject]@{ Exit = 0; Text = 'pg_ctl (PostgreSQL) 17.2' } }
                if ($argv -contains 'start') { if ($script:MockFailStart) { return [pscustomobject]@{ Exit = 1; Text = 'could not start' } }; [IO.File]::WriteAllText((Join-Path $argv[1] 'postmaster.pid'), '1'); return [pscustomobject]@{ Exit = 0; Text = '' } }
                if ($argv -contains 'stop') { if ($script:MockFailStop) { return [pscustomobject]@{ Exit = 1; Text = 'could not stop' } }; if (-not $script:MockKeepPid) { Remove-Item -LiteralPath (Join-Path $argv[1] 'postmaster.pid') -ErrorAction SilentlyContinue }; return [pscustomobject]@{ Exit = 0; Text = '' } }
                return [pscustomobject]@{ Exit = 0; Text = '' } }
            'initdb.exe' { $d = $argv[1]; [void][IO.Directory]::CreateDirectory($d); [IO.File]::WriteAllText((Join-Path $d 'postgresql.conf'), "# mock`n"); return [pscustomobject]@{ Exit = 0; Text = '' } }
            'pg_controldata.exe' { return [pscustomobject]@{ Exit = 0; Text = 'Database system identifier:           7123456789012345678' } }
            'psql.exe' { $c = $script:MockCluster; return [pscustomobject]@{ Exit = 0; Text = ($c.ClusterName + '|' + $c.Data + '|' + $c.Port + '|127.0.0.1|' + $script:MockIdentifier) } }
            default { return [pscustomobject]@{ Exit = 0; Text = '' } }
        }
    }
    $script:MockCluster = [pscustomobject]@{ ClusterName = 'mpdj-dddddddd'; Data = (Join-Path $sp 'mpdj-dddddddd\data'); Port = 55123 }
    $script:FixedPortForTest = 55123
    $holder = @{ Cluster = $null }; $c = $null
    try { $c = New-DisposableCluster 'dddddddd' $sp 'C:\mock-bin' 5290 $holder; T 'cluster: created in order (initdb, config, identifier, start, identity proof, createdb)' (@($calls | Where-Object { $_ -match '^initdb' }).Count -eq 1 -and @($calls | Where-Object { $_ -match '^createdb' }).Count -eq 1 -and $calls.Count -ge 7) ($calls -join ' / ') }
    catch { T 'cluster: created in order' $false $_.Exception.Message }
    T 'cluster: the holder received the cluster object' ([object]::ReferenceEquals($holder.Cluster, $c))
    T 'cluster: ownership marker present and the password file removed' ((Test-Path (Join-Path $sp 'mpdj-dddddddd\owner.marker')) -and -not (Test-Path (Join-Path $sp 'mpdj-dddddddd\pwfile')))
    T 'cluster: database and user are djacc_<run id>' ($c.Database -eq 'djacc_dddddddd' -and $c.User -eq 'djacc_dddddddd')
    T 'cluster: PGPASSFILE points to an empty file inside the run folder, so the owner''s pgpass.conf is never read' ($env:PGPASSFILE -eq (Join-Path $c.Root 'pgpass') -and (Test-Path -LiteralPath $env:PGPASSFILE) -and (Get-Item -LiteralPath $env:PGPASSFILE).Length -eq 0)
    T 'cluster: the password is registered as a secret and is never in an argument list' (($script:Secrets -contains $c.Password) -and -not (($calls -join ' ').Contains($c.Password)))
    $script:MockIdentifier = '1'
    Refused 'identity: a server that reports another system identifier is refused' { Assert-Cluster $c } 'not the cluster created'
    $script:MockIdentifier = '7123456789012345678'
    $script:MockFailStop = $true
    $rec = Remove-DisposableCluster $c $sp
    T 'cleanup: a server that does not stop keeps the folder' (-not $rec.deleted -and (Test-Path -LiteralPath $c.Root) -and $rec.note -match 'did not stop')
    $script:MockFailStop = $false; $script:MockKeepPid = $true
    $rec = Remove-DisposableCluster $c $sp
    T 'cleanup: a pid file that remains after the stop keeps the folder' (-not $rec.deleted -and $rec.note -match 'postmaster.pid still exists')
    $script:MockKeepPid = $false
    $other = Join-Path $sp 'mpdj-eeeeeeee'; [void][IO.Directory]::CreateDirectory($other); [IO.File]::WriteAllText((Join-Path $other 'keep.txt'), 'x')
    $rec = Remove-DisposableCluster $c $sp
    T 'cleanup: the run-owned folder is deleted, a neighbouring folder is untouched' ($rec.deleted -and -not (Test-Path -LiteralPath $c.Root) -and (Test-Path -LiteralPath (Join-Path $other 'keep.txt')))
    $rec = Remove-DisposableCluster $c $sp
    T 'cleanup: a second call is idempotent' ($rec.deleted -and $rec.note -eq 'already removed')
    $fake = [pscustomobject]@{ RunId = 'eeeeeeee'; Root = $other; Data = (Join-Path $other 'data'); Started = $false; Removed = $false; Bin = 'x' }
    $rec = Remove-DisposableCluster $fake $sp
    T 'cleanup: a folder without ownership marker is never deleted' (-not $rec.deleted -and (Test-Path -LiteralPath $other) -and $rec.note -match 'marker is missing')
    # a server whose start fails after the folder exists: the folder of this run is removed, the original failure is reported
    $script:MockCluster = [pscustomobject]@{ ClusterName = 'mpdj-ffffffff'; Data = (Join-Path $sp 'mpdj-ffffffff\data'); Port = 55123 }
    $script:MockFailStart = $true; $h2 = @{ Cluster = $null }; $m = ''
    try { New-DisposableCluster 'ffffffff' $sp 'C:\mock-bin' 5290 $h2 | Out-Null } catch { $m = $_.Exception.Message }
    T 'partial cluster: a failed server start removes the run-owned folder and reports the failure' ($m -match 'pg_ctl start failed' -and $m -match 'was deleted' -and -not (Test-Path -LiteralPath (Join-Path $sp 'mpdj-ffffffff')) -and $null -ne $h2.Cluster)
    $script:MockFailStart = $false
    $script:ExternalHook = { param($exe, $argv) $n = [IO.Path]::GetFileName($exe).ToLowerInvariant(); if ($n -eq 'pg_ctl.exe' -and $argv -contains '--version') { return [pscustomobject]@{ Exit = 0; Text = 'pg_ctl (PostgreSQL) 17.2' } }; if ($n -eq 'initdb.exe') { throw 'initdb failed (mock)' }; return [pscustomobject]@{ Exit = 0; Text = '' } }
    $m = ''; try { New-DisposableCluster 'f1f1f1f1' $sp 'C:\mock-bin' 5290 @{} | Out-Null } catch { $m = $_.Exception.Message }
    T 'partial cluster: an initdb failure removes the run-owned folder and reports the original failure' ($m -match 'initdb failed' -and $m -match 'was deleted' -and -not (Test-Path -LiteralPath (Join-Path $sp 'mpdj-f1f1f1f1')))
    $script:ExternalHook = { param($exe, $argv) return [pscustomobject]@{ Exit = 0; Text = 'pg_ctl (PostgreSQL) 16.1' } }
    Refused 'dependency: a PostgreSQL version other than 17 is refused before anything is created' { New-DisposableCluster 'abababab' $sp 'C:\mock-bin' 5290 @{} | Out-Null } 'PostgreSQL 17'
    T 'dependency: the refused version left no folder behind' (-not (Test-Path -LiteralPath (Join-Path $sp 'mpdj-abababab')))
    $script:ExternalHook = $null
    Refused 'dependency: missing PostgreSQL tools are refused' { New-DisposableCluster 'cdcdcdcd' $sp (Join-Path $root 'no-such-bin') 5290 @{} | Out-Null } 'tool not found'
    $script:FixedPortForTest = 0
    Remove-Item Env:PGPASSWORD, Env:PGPASSFILE -ErrorAction SilentlyContinue
    # library rules
    $lf = Join-Path $root 'lib.xml'; [IO.File]::WriteAllText($lf, '<?xml version="1.0"?><DJ_PLAYLISTS><COLLECTION Entries="1"><TRACK TrackID="1" Name="T" Artist="A" Mix="Original" TotalTime="200" Location="file://localhost/x/t.mp3"/></COLLECTION></DJ_PLAYLISTS>')
    Refused 'library: a supplied library without licence manifest is refused' { Test-LibraryRules $lf $null $null } 'LicenseManifest'
    $mf = Join-Path $root 'lic.csv'; [IO.File]::WriteAllText($mf, "artist,title,version,licenseId,licenseEvidence,bpmSource,keySource,energySource,uncertainty`nA,T,Original,,,x,x,x,`n")
    Refused 'library: a manifest row without licence id is refused' { Test-LibraryRules $lf $mf $null } 'licenseId'
    [IO.File]::WriteAllText($mf, "artist,title,version,licenseId,licenseEvidence,bpmSource,keySource,energySource,uncertainty`nA,T,Original,CC-BY,docs/a.txt,tool,tool,tool,low`nB,U,Original,CC-BY,docs/b.txt,tool,tool,tool,low`n")
    Refused 'library: a manifest with a different row count is refused' { Test-LibraryRules $lf $mf $null } 'rows for'
    [IO.File]::WriteAllText($mf, "artist,title,version,licenseId,licenseEvidence,bpmSource,keySource,energySource,uncertainty`nB,U,Original,CC-BY,docs/b.txt,tool,tool,tool,low`n")
    Refused 'library: a manifest that does not match the tracks is refused' { Test-LibraryRules $lf $mf $null } 'no licence row'
    [IO.File]::WriteAllText($mf, "artist,title,version,licenseId,licenseEvidence,bpmSource,keySource,energySource,uncertainty`nA,T,Original,CC-BY,docs/a.txt,tool,tool,tool,low`n")
    Test-LibraryRules $lf $mf $null; T 'library: a complete manifest is accepted' $true
    $au = Join-Path $root 'auth.json'; [IO.File]::WriteAllText($au, (@{ sourcePath = 'D:\Music'; destinationPath = (Join-Path $root 'other.xml'); approvedBy = 'owner'; date = '2026-12-22' } | ConvertTo-Json))
    Refused 'library: an authorization whose destination differs from -LibraryXml is refused' { Test-LibraryRules $lf $mf $au } 'destination'
    Refused 'library: a missing authorization file is refused' { Test-LibraryRules $lf $mf (Join-Path $root 'none.json') } 'not found'
    # mock-driven pipeline
    $script:ApiHook = New-FakeApi $lib1
    $script:ApiBase = 'http://fake'
    $dir = Join-Path $root 'run1'; $script:Calls.Clear(); $script:Results.Clear()
    $out = Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 $dir 2
    T 'pipeline: six evidence items and six blinded playlists' ($out.Items.Count -eq 6 -and @(Get-ChildItem (Join-Path $dir 'listening') -Filter 'set-*.m3u8').Count -eq 6)
    T 'pipeline: forms for two raters x six sets' (@(Get-ChildItem (Join-Path $dir 'forms') -Filter 'rater-*.csv').Count -eq 12)
    T 'pipeline: blinding key present and every label unique' ((@(((Get-Content (Join-Path $dir 'blinding\key.json') -Raw) | ConvertFrom-Json).items | ForEach-Object { $_.label } | Select-Object -Unique)).Count -eq 6)
    T 'pipeline: playlists do not reveal scenario or configuration' ((Get-ChildItem (Join-Path $dir 'listening') -File | ForEach-Object { [IO.File]::ReadAllText($_.FullName) }) -join '' -notmatch '(?i)rediscovery|scenario|health')
    T 'pipeline: every set lies in the 45-60 minute window and is deterministic' (@($out.Checks | Where-Object { -not $_.durationInWindow -or -not $_.deterministic }).Count -eq 0) (($out.Checks | ForEach-Object { "$($_.scenario)/$($_.config)=$($_.durationSeconds)" }) -join ' ')
    T 'pipeline: history, previews, exports and automated checks are written' ((Test-Path (Join-Path $dir 'history\history.json')) -and (Test-Path (Join-Path $dir 'automated-checks.csv')) -and @(Get-ChildItem (Join-Path $dir 'exports') -File).Count -ge 13)
    T 'pipeline: the library is imported as a Rekordbox collection and every export passes' (@($script:Calls | Where-Object { $_.Path -like '/api/v1/imports/rekordbox*' }).Count -eq 1 -and @($script:Results | Where-Object { $_.Name -like 'export:*' -and -not $_.Ok }).Count -eq 0)
    T 'pipeline: Rediscovery applied counted and informative flag consistent' ($out.Informative -eq ($out.AppliedScenarios -ge 2) -and $out.AppliedScenarios -eq 3) "applied in $($out.AppliedScenarios)"
    T 'pipeline: previews were requested before any of the six sets was saved' ((@($script:Calls | Where-Object { $_.Path -eq '/api/v1/sets/journeys' } | Select-Object -Last 1).N) -lt (@($script:Calls | Where-Object { $_.Path -eq '/api/v1/sets/generate' } | Select-Object -Last 6 | Select-Object -First 1).N))
    $usage = (Get-Content (Join-Path $dir 'history\usage-counts.json') -Raw) | ConvertFrom-Json
    T 'history: the usage counts read back from the API equal the seed, and never-used, once-used and habitually reused tracks all exist' ($usage.habitual -gt 0 -and $usage.usedOnce -gt 0 -and $usage.neverUsed -gt 0 -and $usage.integrityComplete -and @($script:Results | Where-Object { $_.Name -like 'history: the saved-set usage counts read from the API*' -and $_.Ok }).Count -eq 1 -and @($usage.tracks | Where-Object { $_.seededSavedSets -ne $_.reportedSavedSets }).Count -eq 0) "never used $($usage.neverUsed), once $($usage.usedOnce), habitual $($usage.habitual)"
    T 'history: the usage counts were re-read after the previews and are unchanged, so OFF and ON shared one history' (@($script:Results | Where-Object { $_.Name -like 'history: the saved-set usage counts are unchanged after all previews*' -and $_.Ok }).Count -eq 1)
    T 'history: habitual sets were saved twice with the scenario request, so the ordinary picks are in two saved sets' (@((ConvertFrom-Json -InputObject (Get-Content (Join-Path $dir 'history\history.json') -Raw)) | Where-Object { $_.kind -eq 'habitual' }).Count -eq 6 -and $usage.habitual -ge 30)
    T 'rediscovery diagnostics: in every scenario matching is a strict subset of eligible, Rediscovery is applied and the selection differs from OFF' (@($out.Comparison | Where-Object { $_.matchingIsStrictSubset -and $_.selectionDiffers -and $_.comparisonInformative -and $_.rediscoveryStatus -eq 'applied' -and $_.positionsDiffering -gt 0 -and $_.tracksOnlyInOn -gt 0 }).Count -eq 3 -and $out.ChangedScenarios -eq 3 -and $out.DiscriminatingScenarios -eq 3)
    T 'rediscovery diagnostics: json and csv are written for every scenario' ((Test-Path (Join-Path $dir 'rediscovery-comparison.json')) -and @(Get-Content (Join-Path $dir 'rediscovery-comparison.csv')).Count -eq 4)
    T 'save: the supported edit endpoint (PUT /sets/{id}/tracks) was used for each of the six sets and every saved set equals its preview' (@($script:Calls | Where-Object { $_.Method -eq 'PUT' -and $_.Path -like '/api/v1/sets/*/tracks' }).Count -eq 6 -and @($script:Results | Where-Object { $_.Name -like 'save:*' -and $_.Ok }).Count -eq 6)
    T 'save: saved-sets.json records the history condition and the regeneration comparison for each saved set' (@((ConvertFrom-Json -InputObject (Get-Content (Join-Path $dir 'exports\saved-sets.json') -Raw)) | Where-Object { $null -ne $_.regenerationAtSaveEqualsPreview -and $_.savedEqualsPreview -and $_.savedBy -match 'PUT' }).Count -eq 6)
    Write-EvidenceManifest $dir ([ordered]@{ runId = 'selftest'; note = 'mock run' }); Write-Sha256Sums $dir; Assert-EvidenceClean $dir
    T 'evidence: SHA256SUMS written and every listed hash verifies' (@(Get-Content (Join-Path $dir 'SHA256SUMS') | Where-Object { $_ -match '^([0-9a-f]{64}) \*(.+)$' -and (Get-Sha256File (Join-Path $dir $Matches[2])) -ne $Matches[1] }).Count -eq 0)
    $script:Secrets.Add('s3cret-value-123'); Write-TextFile (Join-Path $dir 'leak.txt') 's3cret-value-123'
    Refused 'evidence: a secret value in an evidence file is detected' { Assert-EvidenceClean $dir } 'secret value'
    Remove-Item -LiteralPath (Join-Path $dir 'leak.txt'); [void]$script:Secrets.Remove('s3cret-value-123')
    Say '--- control runs: the FAIL lines printed by the pipeline in the next block are the expected detections ---'
    foreach ($ctl in @('short', 'nondeterministic', 'notapplied')) {
        $script:ApiHook = New-FakeApi $lib1 -Defect $ctl; $script:Calls.Clear(); $script:Results.Clear()
        $o = Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 (Join-Path $root "run-$ctl") 2
        if ($ctl -eq 'short') { T 'control: a set outside 45-60 minutes is reported as a failed check' (@($script:Results | Where-Object { -not $_.Ok -and $_.Name -match 'duration 45-60' }).Count -ge 1) }
        if ($ctl -eq 'nondeterministic') { T 'control: a repeated generation that differs is reported' (@($script:Results | Where-Object { -not $_.Ok -and $_.Name -match 'determinism' }).Count -ge 1) }
        if ($ctl -eq 'notapplied') { T 'control: Rediscovery not applied makes the comparison not informative' (-not $o.Informative -and $o.AppliedScenarios -eq 0) }
    }
    # R3 controls: a regeneration that drifts is reported and the saved set is still the preview; a save endpoint that ignores the preview is caught
    $script:ApiHook = New-FakeApi $lib1 -Defect 'drift'; $script:Calls.Clear(); $script:Results.Clear(); $script:Notes.Clear()
    $o = Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 (Join-Path $root 'run-drift') 2
    T 'control: when the regeneration at save time differs from the preview the saved sets still equal their previews and the drift is reported' (@($script:Results | Where-Object { $_.Name -like 'save:*' -and $_.Ok }).Count -eq 6 -and (@($script:Notes) -join ' ') -match 'differed from the preview in 6 of 6') (@($script:Notes) -join ' | ')
    $script:ApiHook = New-FakeApi $lib1 -Defect 'drift,putignored'; $script:Calls.Clear(); $script:Results.Clear(); $script:Notes.Clear()
    $o = Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 (Join-Path $root 'run-putignored') 2
    T 'control: a save endpoint that does not apply the previewed tracks is reported as failed checks' (@($script:Results | Where-Object { $_.Name -like 'save:*' -and -not $_.Ok }).Count -eq 6)
    # R1 controls: usage counts that differ from the seed stop the run; a seed without habitual sets shows applied-but-not-changed
    foreach ($ctl in @('usagecounts', 'usageincomplete')) {
        $script:ApiHook = New-FakeApi $lib1 -Defect $ctl; $script:Calls.Clear(); $script:Results.Clear()
        Refused "control: usage counts that cannot be confirmed ($ctl) stop the run before any preview" { Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 (Join-Path $root "run-$ctl") 2 } 'usage counts'
        T "control: no preview was requested after the failed usage check ($ctl)" (@($script:Calls | Where-Object { $_.Path -eq '/api/v1/sets/journeys' }).Count -eq 0)
    }
    $script:ApiHook = New-FakeApi $lib1 -Defect 'usageincompleteafter'; $script:Calls.Clear(); $script:Results.Clear()
    Refused 'control: a usage re-read after the previews that the product reports as incomplete stops the run' { Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 (Join-Path $root 'run-incomplete-after') 2 } 'did not share one history'
    $script:ApiHook = New-FakeApi $lib1 -Defect 'contaminate'; $script:Calls.Clear(); $script:Results.Clear()
    Refused 'control: a preview that changes the saved-set history (state contamination between the paired comparisons) stops the run' { Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 (Join-Path $root 'run-contaminate') 2 } 'did not share one history'
    $scenNoHabitual = $scen | ConvertTo-Json -Depth 20 | ConvertFrom-Json
    $scenNoHabitual.historySeed.sets = @($scenNoHabitual.historySeed.sets | Where-Object { $_.kind -ne 'habitual' })
    $script:ApiHook = New-FakeApi $lib1; $script:Calls.Clear(); $script:Results.Clear(); $script:Notes.Clear()
    $o = Invoke-AcceptancePipeline $scenNoHabitual $lib1.Xml $lib1.Sha256 (Join-Path $root 'run-nohabitual') 2
    T 'control: without habitual sets every eligible track matches, the selections are identical, Rediscovery still reports applied and the comparison is flagged not discriminating' ($o.AppliedScenarios -eq 3 -and $o.ChangedScenarios -eq 0 -and $o.DiscriminatingScenarios -eq 0 -and @($o.Comparison | Where-Object { $_.matchingIsStrictSubset -or $_.selectionDiffers -or $_.comparisonInformative }).Count -eq 0 -and (@($script:Notes) -join ' ') -match 'nothing to discriminate') (@($script:Notes) -join ' | ')
    $script:ApiHook = New-FakeApi $lib1 -Defect 'import'; $script:Calls.Clear(); $script:Results.Clear()
    Refused 'control: an import that does not account for every track stops the run' { Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 (Join-Path $root 'run-import') 2 } 'did not account'
    foreach ($ctl in @('http500', 'export422')) {
        $script:ApiHook = New-FakeApi $lib1 -Defect $ctl; $script:Calls.Clear(); $script:Results.Clear(); $m = ''
        try { Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 (Join-Path $root "run-$ctl") 2 | Out-Null } catch { $m = $_.Exception.Message }
        T "control: an HTTP error ($ctl) stops the run with its status" ($m -match 'HTTP (500|422)') $m
    }
    $script:ApiHook = New-FakeApi $lib1 -Defect 'nocapability'; $script:Calls.Clear(); $script:Results.Clear()
    Refused 'control: a missing capability stops the run' { Invoke-AcceptancePipeline $scen $lib1.Xml $lib1.Sha256 (Join-Path $root 'run-cap') 2 } 'capability'
    $script:ApiHook = $null
    # the live orchestration end to end, with every external program and the HTTP layer mocked (no process, no network, no database)
    $liveRepo = Join-Path $root 'live-repo'; [void][IO.Directory]::CreateDirectory((Join-Path $liveRepo '.local'))
    $liveParent = Join-Path $root 'live-parent'; [void][IO.Directory]::CreateDirectory($liveParent)
    $liveEvidence = Join-Path $root 'live-ev'
    $saveAll = @{ Repo = $script:Repository; E = $script:EvidenceRoot; C = $script:ClusterParent; B = $script:PostgresBin; U = $script:ApiUrl; S = $script:ScenariosFile; X = $script:LibraryXml; SL = $script:StartLocalPath }
    $script:Repository = $liveRepo; $script:EvidenceRoot = $liveEvidence; $script:ClusterParent = $liveParent; $script:PostgresBin = 'C:\mock-bin'; $script:ApiUrl = 'http://localhost:5799'; $script:ScenariosFile = $scenFile; $script:LibraryXml = $null
    $script:StartLocalPath = Join-Path $liveRepo 'Start-Local.ps1'
    $state = Join-Path $liveRepo '.local\start-local.state'
    $script:FixedPortForTest = 55321
    $script:LiveCalls = New-Object Collections.Generic.List[string]
    $script:MockStartLocalOk = $true; $script:MockStopLocalOk = $true; $script:MockFailStop = $false; $script:MockKeepPid = $false; $script:MockFailStart = $false; $script:MockIdentifier = '7123456789012345678'; $script:MockStartMode = ''; $script:MockSeenEnv = -1
    $script:ExternalHook = {
        param($exe, $argv)
        $name = [IO.Path]::GetFileName($exe).ToLowerInvariant(); $script:LiveCalls.Add("$name $($argv -join ' ')")
        switch ($name) {
            'pg_ctl.exe' {
                if ($argv -contains '--version') { return [pscustomobject]@{ Exit = 0; Text = 'pg_ctl (PostgreSQL) 17.2' } }
                if ($argv -contains 'start') { [IO.File]::WriteAllText((Join-Path $argv[1] 'postmaster.pid'), '1'); return [pscustomobject]@{ Exit = 0; Text = '' } }
                if ($argv -contains 'stop') { if ($script:MockFailStop) { return [pscustomobject]@{ Exit = 1; Text = 'could not stop' } }; Remove-Item -LiteralPath (Join-Path $argv[1] 'postmaster.pid') -ErrorAction SilentlyContinue; return [pscustomobject]@{ Exit = 0; Text = '' } }
                return [pscustomobject]@{ Exit = 0; Text = '' } }
            'initdb.exe' { $d = $argv[1]; [void][IO.Directory]::CreateDirectory($d); [IO.File]::WriteAllText((Join-Path $d 'postgresql.conf'), "# mock`n"); $script:MockCluster = [pscustomobject]@{ ClusterName = ('mpdj-' + (Split-Path (Split-Path $d -Parent) -Leaf).Substring(5)); Data = $d; Port = 55321 }; return [pscustomobject]@{ Exit = 0; Text = '' } }
            'pg_controldata.exe' { return [pscustomobject]@{ Exit = 0; Text = 'Database system identifier:           7123456789012345678' } }
            'psql.exe' { $c = $script:MockCluster; return [pscustomobject]@{ Exit = 0; Text = ($c.ClusterName + '|' + $c.Data + '|' + $c.Port + '|127.0.0.1|' + $script:MockIdentifier) } }
            'git' { return [pscustomobject]@{ Exit = 0; Text = ('a' * 40) } }
            'dotnet' { return [pscustomobject]@{ Exit = 0; Text = '10.0.405' } }
            'powershell.exe' {
                if ($argv -contains '-Stop') { if ($script:MockStopLocalOk) { Remove-Item -LiteralPath $state -ErrorAction SilentlyContinue; return [pscustomobject]@{ Exit = 0; Text = 'stopped' } }; return [pscustomobject]@{ Exit = 1; Text = 'could not stop the API' } }
                if (-not $script:MockStartLocalOk) { return [pscustomobject]@{ Exit = 1; Text = "START REFUSED: mock`nHost=127.0.0.1;Password=hunter2-refusal" } }
                [IO.File]::WriteAllText($state, 'mock')
                $script:MockSeenEnv = @(Get-ChildItem Env: | Where-Object { $_.Name -match '^(PGDJACCTEST|ConnectionStrings__DjaccTest)$' }).Count
                $cs = [string]$env:MIXPILOT_LOCAL_CONNECTION
                [void]($cs -match 'Port=(\d+);Database=([^;]+);Username=([^;]+)'); $tgt = "127.0.0.1:$($Matches[1])/$($Matches[2])/$($Matches[3])"
                $sid = $argv[[Array]::IndexOf($argv, '-ExpectedSystemIdentifier') + 1]; $url = $argv[[Array]::IndexOf($argv, '-ApiUrl') + 1]
                if ($script:MockStartMode -eq 'wrongid') { $sid = '1' }
                if ($script:MockStartMode -eq 'wrongport') { $tgt = "127.0.0.1:$([int]$Matches[1] + 1)/$($Matches[2])/$($Matches[3])" }
                if ($script:MockStartMode -eq 'wrongdb') { $tgt = "127.0.0.1:$($Matches[1])/djacc_ffffffff/$($Matches[3])" }
                $out = @('Build started...', 'Password=hunter2-noise', 'info: Microsoft.EntityFrameworkCore.Migrations[20402] Applying migration', 'runtime gate: PASS (installed runtimes only; a published artifact needs its own run with -PublishPath)', "target verified: $tgt, cluster $sid")
                if ($script:MockStartMode -eq 'gateleak') { $out[3] = $out[3] + ' Password=hunter2-trailing' }
                if ($script:MockStartMode -ne 'nomigrations') { $out += "migrations: 9 applied, in order, none pending ($tgt)" }
                $out += "START OK: the API answers /health/ready on $url (stop it with -Stop)"
                if ($script:MockStartMode -eq 'swap') { $script:MockIdentifier = '1' }
                return [pscustomobject]@{ Exit = 0; Text = ($out -join "`n") } }
            default { return [pscustomobject]@{ Exit = 0; Text = '' } }
        }
    }
    function Reset-Live { $script:Calls.Clear(); $script:Results.Clear(); $script:Notes.Clear(); $script:LiveCalls.Clear(); Remove-Item -LiteralPath $state -ErrorAction SilentlyContinue; foreach ($d in @(Get-ChildItem $liveParent -Directory -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $d.FullName -Recurse -Force } }
    function Get-LatestEvidence { @(Get-ChildItem $liveEvidence -Directory -ErrorAction SilentlyContinue | Sort-Object LastWriteTime)[-1].FullName }
    # 1 happy path
    Reset-Live; $script:ApiHook = New-FakeApi $lib1
    $env:PGDJACCTEST = 'x'; $env:ConnectionStrings__DjaccTest = 'x'
    [void](Invoke-LiveRun); $code = $script:LiveExit; $ev = Get-LatestEvidence
    T 'live run (mocked): inherited PG* and ConnectionStrings__* variables are removed before Start-Local.ps1 starts' ($script:MockSeenEnv -eq 0 -and -not $env:PGDJACCTEST -and -not $env:ConnectionStrings__DjaccTest) "variables seen by Start-Local: $($script:MockSeenEnv)"
    T 'live run (mocked): a complete run exits 0, deletes only its own cluster folder, stops the API and leaves no lock or state file' ($code -eq 0 -and @(Get-ChildItem $liveParent -Directory -Force).Count -eq 0 -and -not (Test-Path $state) -and -not (Test-Path (Join-Path $liveRepo '.local\dj-acceptance.lock'))) "exit $code"
    T 'live run (mocked): the evidence holds the report, cleanup record, manifest, run.json and valid hashes without credentials or the cluster path' ((Test-Path (Join-Path $ev 'report.md')) -and ((Get-Content (Join-Path $ev 'cleanup.json') -Raw) | ConvertFrom-Json).deleted -and (Test-Path (Join-Path $ev 'run.json')) -and (Test-Path (Join-Path $ev 'SHA256SUMS')) -and ((Get-Content (Join-Path $ev 'manifest.json') -Raw) -notmatch [regex]::Escape($liveParent)))
    T 'live run (mocked): the API was started once through Start-Local with -ApplyMigrations and the cluster identifier, then stopped once' (@($script:LiveCalls | Where-Object { $_ -match 'start-local.ps1.*-ApplyMigrations.*-ExpectedSystemIdentifier 7123456789012345678' }).Count -eq 1 -and @($script:LiveCalls | Where-Object { $_ -match '-Stop' }).Count -eq 1)
    T 'live run (mocked): no program was started with the password on its command line' (-not (($script:LiveCalls -join ' ') -match 'Password'))
    $sl = Get-Content (Join-Path $ev 'start-local.txt') -Raw; $mf = (Get-Content (Join-Path $ev 'manifest.json') -Raw) | ConvertFrom-Json
    T 'live run (mocked): start-local.txt keeps only the four allowlisted status lines for this run''s target (no build output, EF diagnostics or password) and its SHA-256 is in the manifest' (($sl -match 'runtime gate: PASS') -and ($sl -match 'target verified: 127\.0\.0\.1:55321/djacc_[0-9a-f]{8}/djacc_[0-9a-f]{8}, cluster 7123456789012345678') -and ($sl -match 'migrations: 9 applied') -and ($sl -match 'START OK') -and ($sl -match 'exitCode: 0') -and ($sl -match 'verified: True') -and ($sl -match 'omittedLines: 3') -and ($sl -notmatch 'hunter2|Password|Build started|EntityFramework') -and ($null -ne (Get-Prop $mf 'startLocal')) -and ((Get-Prop (Get-Prop $mf 'startLocal') 'sha256') -eq (Get-Sha256File (Join-Path $ev 'start-local.txt'))) -and ((Get-Prop (Get-Prop $mf 'startLocal') 'verified') -eq $true)) $sl
    T 'live run (mocked): the evidence holds the usage counts, the comparison diagnostics and a report table that separates applied from changed' ((Test-Path (Join-Path $ev 'history\usage-counts.json')) -and (Test-Path (Join-Path $ev 'rediscovery-comparison.json')) -and ((Get-Content (Join-Path $ev 'report.md') -Raw) -match 'Applied does not mean changed') -and (((Get-Content (Join-Path $ev 'run.json') -Raw) | ConvertFrom-Json).rediscoveryChangedScenarios -eq 3))
    # 2 a failing scenario: the run fails but everything is cleaned up
    Reset-Live; $script:ApiHook = New-FakeApi $lib1 -Defect 'http500'
    [void](Invoke-LiveRun); $code = $script:LiveExit
    T 'live run (mocked): a failed scenario exits 1, still stops the API and deletes the cluster folder, and keeps a log tail' ($code -eq 1 -and -not (Test-Path $state) -and @(Get-ChildItem $liveParent -Directory -Force).Count -eq 0) "exit $code"
    # 3 the API does not stop: the cluster is kept
    Reset-Live; $script:ApiHook = New-FakeApi $lib1; $script:MockStopLocalOk = $false
    [void](Invoke-LiveRun); $code = $script:LiveExit; $ev = Get-LatestEvidence
    T 'live run (mocked): if the API does not stop, the cluster folder is kept and the cleanup record says so' ($code -eq 1 -and @(Get-ChildItem $liveParent -Directory -Force).Count -eq 1 -and -not ((Get-Content (Join-Path $ev 'cleanup.json') -Raw) | ConvertFrom-Json).deleted -and ((Get-Content (Join-Path $ev 'cleanup.json') -Raw) -match 'API did not stop')) "exit $code"
    $script:MockStopLocalOk = $true
    # 4 Start-Local refuses: no API to stop, the cluster is removed
    Reset-Live; $script:ApiHook = New-FakeApi $lib1; $script:MockStartLocalOk = $false
    [void](Invoke-LiveRun); $code = $script:LiveExit
    $ev = Get-LatestEvidence; $sl = Get-Content (Join-Path $ev 'start-local.txt') -Raw
    T 'live run (mocked): when Start-Local.ps1 refuses, the run fails, stops nothing it did not start and deletes the cluster folder' ($code -eq 1 -and @($script:LiveCalls | Where-Object { $_ -match '-Stop' }).Count -eq 0 -and @(Get-ChildItem $liveParent -Directory -Force).Count -eq 0) "exit $code"
    T 'live run (mocked): a refused start is recorded accurately (exit code, verified False, the refusal text) without the connection settings from its output' (($sl -match 'exitCode: 1') -and ($sl -match 'verified: False') -and ($sl -match 'START REFUSED: mock') -and ($sl -notmatch 'hunter2|Password|Host=')) $sl
    $script:MockStartLocalOk = $true
    # 4b Start-Local exits 0 but does not report the migrations, or reports another cluster: the start is not accepted, the API it left is stopped, the cluster removed
    foreach ($mode in @('nomigrations', 'wrongid', 'wrongport', 'wrongdb', 'gateleak')) {
        Reset-Live; $script:ApiHook = New-FakeApi $lib1; $script:MockStartMode = $mode
        [void](Invoke-LiveRun); $code = $script:LiveExit; $ev = Get-LatestEvidence; $sl = Get-Content (Join-Path $ev 'start-local.txt') -Raw
        T "live run (mocked): a start that exits 0 but fails verification ($mode) is not reported as success, is stopped and cleaned up" ($code -eq 1 -and ($sl -match 'verified: False') -and ($sl -match 'problem: ') -and ($sl -notmatch 'hunter2') -and @($script:LiveCalls | Where-Object { $_ -match '-Stop' }).Count -eq 1 -and @(Get-ChildItem $liveParent -Directory -Force).Count -eq 0 -and -not (Test-Path $state) -and @($script:Calls | Where-Object { $_.Path -like '/api/v1/sets/*' }).Count -eq 0) "$mode exit $code"
    }
    # 4c F3: the cluster identity is proven again after the API started; a server that then answers with another identifier stops the run
    Reset-Live; $script:ApiHook = New-FakeApi $lib1; $script:MockStartMode = 'swap'
    [void](Invoke-LiveRun); $code = $script:LiveExit
    T 'live run (mocked): the cluster identity is re-verified after the API started; a changed system identifier fails the run before any API call and everything is cleaned up' ($code -eq 1 -and @($script:Results | Where-Object { -not $_.Ok -and $_.Detail -match 'not the cluster created' }).Count -ge 1 -and $script:Calls.Count -eq 0 -and @(Get-ChildItem $liveParent -Directory -Force).Count -eq 0 -and -not (Test-Path $state)) "exit $code"
    $script:MockStartMode = ''; $script:MockIdentifier = '7123456789012345678'
    $script:MockStartLocalOk = $true
    # 5 a state file that this run did not create refuses the run before anything starts
    Reset-Live; [IO.File]::WriteAllText($state, 'someone else')
    Refused 'live run (mocked): an existing Start-Local state file refuses the run and is never stopped' { Invoke-LiveRun } 'state'
    T 'live run (mocked): nothing was started and the foreign state file is untouched' (@($script:LiveCalls).Count -eq 0 -and (Test-Path $state) -and @(Get-ChildItem $liveParent -Directory -Force).Count -eq 0)
    Remove-Item -LiteralPath $state
    # 6 a second run in the same checkout is refused while the first holds the lock
    Reset-Live
    $held = New-Object IO.FileStream((Join-Path $liveRepo '.local\dj-acceptance.lock'), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
    Refused 'live run (mocked): a second run in the same checkout is refused' { Invoke-LiveRun } 'another acceptance run'
    $held.Dispose()
    T 'live run (mocked): the lock disappears when its holder ends' (-not (Test-Path (Join-Path $liveRepo '.local\dj-acceptance.lock')))
    # 7 an unreadable run folder is not deleted (the marker is gone before cleanup): simulate by an interrupted state, the holder keeps the cluster object
    $script:ExternalHook = $null; $script:ApiHook = $null; $script:FixedPortForTest = 0
    $script:Repository = $saveAll.Repo; $script:EvidenceRoot = $saveAll.E; $script:ClusterParent = $saveAll.C; $script:PostgresBin = $saveAll.B; $script:ApiUrl = $saveAll.U; $script:ScenariosFile = $saveAll.S; $script:LibraryXml = $saveAll.X; $script:StartLocalPath = $saveAll.SL
    Remove-Item Env:PGPASSWORD, Env:PGPASSFILE -ErrorAction SilentlyContinue
    # aggregation
    $agg = Join-Path $root 'agg'; foreach ($d in 'blinding', 'forms') { [void][IO.Directory]::CreateDirectory((Join-Path $agg $d)) }
    $items = @(); $n = 0; foreach ($sc in 'A', 'B', 'C') { foreach ($cfg in 'off', 'on') { $n++; $items += [ordered]@{ label = "set-$n"; scenario = $sc; rediscovery = $cfg } } }
    Write-TextFile (Join-Path $agg 'blinding\key.json') ([ordered]@{ items = $items } | ConvertTo-Json -Depth 5)
    Write-TextFile (Join-Path $agg 'run.json') '{"rediscoveryAppliedScenarios":3}'
    Write-TextFile (Join-Path $agg 'defects.csv') 'id,severity,item,position,description,evidence,steps,foundBy'
    function Write-Forms($scoreFor, [int]$raters) { foreach ($f in @(Get-ChildItem (Join-Path $agg 'forms') -File)) { Remove-Item -LiteralPath $f.FullName }
        for ($r = 1; $r -le $raters; $r++) { foreach ($it in $items) { $rows = @('raterId,item,dimension,score,evidence'); foreach ($d in 'Track selection', 'Transition compatibility', 'Energy progression', 'Musical coherence', 'Constraint adherence', 'Overall usability') { $rows += "rater-$r,$($it.label),$d,$(& $scoreFor $it $d),x" }; Write-TextFile (Join-Path $agg ("forms\rater-{0}-{1}.csv" -f $r, $it.label)) ($rows -join "`n") } } }
    Write-Forms { param($it, $d) 4 } 2
    $res = Invoke-Aggregate $agg
    T 'aggregate: all scores 4 -> thresholds met for OFF and ON, comparison met' ($res.off.thresholdsMet -and $res.on.thresholdsMet -and $res.comparison.nonInferiorityMet -and $res.off.mean -eq 4 -and $res.off.distinctScenarios -eq 3)
    Write-Forms { param($it, $d) $(if ($it.scenario -eq 'B' -and $it.rediscovery -eq 'off') { 3 } else { 5 }) } 2
    $res = Invoke-Aggregate $agg
    T 'aggregate: one set at 3 fails the per-set floor although the mean is above 4.0' (-not $res.off.thresholdsMet -and $res.off.mean -ge 4.0 -and $res.off.setsBelow35 -eq 1)
    Write-Forms { param($it, $d) $(if ($it.rediscovery -eq 'on') { 4 } else { 5 }) } 2
    $res = Invoke-Aggregate $agg
    T 'aggregate: ON worse than OFF by 1.0 fails the non-inferiority rule' (-not $res.comparison.nonInferiorityMet -and $res.comparison.meanDifference -eq -1)
    Write-Forms { param($it, $d) $(if ($it.rediscovery -eq 'on' -and $it.scenario -eq 'A' -and $d -eq 'Overall usability') { 1 } else { 5 }) } 2
    $res = Invoke-Aggregate $agg
    T 'aggregate: mean difference within the margin but one scenario below -0.5 fails (worst scenario rule)' (-not $res.comparison.nonInferiorityMet -and $res.comparison.meanDifference -ge -0.25 -and $res.comparison.worstScenario -lt -0.5) "mean $($res.comparison.meanDifference) worst $($res.comparison.worstScenario)"
    Write-Forms { param($it, $d) $(if ($it.rediscovery -eq 'on' -and $it.scenario -eq 'A' -and $d -eq 'Overall usability') { 2 } else { 5 }) } 2
    $res = Invoke-Aggregate $agg
    T 'aggregate: exactly -0.5 in one scenario with a mean above -0.25 meets the rule' ($res.comparison.nonInferiorityMet -and $res.comparison.worstScenario -eq -0.5) "mean $($res.comparison.meanDifference) worst $($res.comparison.worstScenario)"
    Write-Forms { param($it, $d) 4 } 2
    Write-TextFile (Join-Path $agg 'run.json') '{"rediscoveryAppliedScenarios":1}'
    $res = Invoke-Aggregate $agg
    T 'aggregate: Rediscovery applied in one scenario -> not informative' (-not $res.comparison.informative -and $res.comparison.verdict -match 'NOT INFORMATIVE')
    Remove-Item -LiteralPath (Join-Path $agg 'run.json')
    $res = Invoke-Aggregate $agg
    T 'aggregate: a missing run.json is treated as not informative' (-not $res.comparison.informative)
    Write-TextFile (Join-Path $agg 'run.json') '{"rediscoveryAppliedScenarios":3,"rediscoveryChangedScenarios":0}'
    $res = Invoke-Aggregate $agg
    T 'aggregate: a run in which Rediscovery changed no selection says so in the result and in result.json' (((Get-Content (Join-Path $agg 'result.md') -Raw) -match 'changed the selection in 0 of 3') -and $res.comparison.selectionChangedScenarios -eq 0)
    Write-TextFile (Join-Path $agg 'run.json') '{"rediscoveryAppliedScenarios":3}'
    Write-TextFile (Join-Path $agg 'defects.csv') "id,severity,item,position,description,evidence,steps,foundBy`n1,critical (musical),set-1,4,unusable transition,t=12:03,play,rater-1"
    $res = Invoke-Aggregate $agg
    T 'aggregate: a critical defect in an OFF item fails the OFF thresholds, not the ON thresholds, and is not a new ON defect' (-not $res.off.thresholdsMet -and $res.off.criticalDefects -eq 1 -and $res.on.criticalDefects -eq 0 -and $res.comparison.nonInferiorityMet)
    Write-TextFile (Join-Path $agg 'defects.csv') "id,severity,item,position,description,evidence,steps,foundBy`n1,critical (technical),set-2,4,wrong order,t=1,play,rater-1"
    $res = Invoke-Aggregate $agg
    T 'aggregate: a critical defect only in an ON item is a new critical defect and fails the comparison' (-not $res.on.thresholdsMet -and -not $res.comparison.nonInferiorityMet)
    Write-TextFile (Join-Path $agg 'defects.csv') "id,severity,item,position,description,evidence,steps,foundBy`n1,critical (technical),,,corrupt library,x,y,rater-1"
    $res = Invoke-Aggregate $agg
    T 'aggregate: a critical defect without an item counts for both configurations' (-not $res.off.thresholdsMet -and -not $res.on.thresholdsMet)
    Write-TextFile (Join-Path $agg 'defects.csv') 'id,severity,item,position,description,evidence,steps,foundBy'
    # A1: defects.csv is validated; invalid data can never give a passing result
    Write-Forms { param($it, $d) 4 } 2
    function Set-Defects([string]$body) { Write-TextFile (Join-Path $agg 'defects.csv') ('id,severity,item,position,description,evidence,steps,foundBy' + $(if ($body) { "`n" + $body } else { '' })) }
    function Assert-DefectsRejected([string]$name, [string]$body, [string]$pattern) {
        Set-Defects $body; $m = ''; try { [void](Invoke-Aggregate $agg) } catch { $m = $_.Exception.Message }
        $r = ConvertFrom-Json -InputObject (Get-Content (Join-Path $agg 'result.json') -Raw)
        T $name ($m -match '^REFUSED' -and $m -match $pattern -and -not $r.off.thresholdsMet -and -not $r.on.thresholdsMet -and -not $r.comparison.nonInferiorityMet -and $r.comparison.verdict -match 'NOT EVALUATED' -and $r.off.defectValidation -eq 'FAILED' -and $r.defects.validation -eq 'FAILED' -and @($r.defects.errors).Count -ge 1) $m
    }
    Set-Defects ''
    $res = Invoke-Aggregate $agg
    T 'defects: no defects (header only) with passing scores meets both thresholds' ($res.off.thresholdsMet -and $res.on.thresholdsMet -and $res.off.defectValidation -eq 'passed' -and $res.comparison.nonInferiorityMet)
    Set-Defects "1,critical (musical),set-1,4,unusable transition,t=12:03,play,rater-1"
    $res = Invoke-Aggregate $agg
    T 'defects: a valid critical (musical) defect in an OFF item fails the OFF thresholds only' (-not $res.off.thresholdsMet -and $res.off.criticalDefects -eq 1 -and $res.on.thresholdsMet -and $res.off.defectValidation -eq 'passed')
    Set-Defects "2,critical (technical),set-2,,wrong track order in the export,exports/A-on.m3u8,compare,rater-2"
    $res = Invoke-Aggregate $agg
    T 'defects: a valid critical (technical) defect in an ON item fails the ON thresholds and the comparison' (-not $res.on.thresholdsMet -and $res.on.criticalDefects -eq 1 -and -not $res.comparison.nonInferiorityMet)
    Set-Defects "3,  Critical   (Musical)  ,  SET-1  ,4,unusable transition,t=1,play,rater-1"
    $res = Invoke-Aggregate $agg
    T 'defects: surrounding whitespace, repeated spaces and letter case in the severity and item are normalised and the defect still counts' (-not $res.off.thresholdsMet -and $res.off.criticalDefects -eq 1)
    Set-Defects "4,major,set-3,2,a poor but mixable transition,t=5,play,rater-1`n5,minor,,,small tweak,t=6,play,rater-2`n6,informational,set-4,,observation only,t=7,play,rater-1`n7,minor,SET-5,3,x,y,z,rater-1"
    $res = Invoke-Aggregate $agg
    T 'defects: valid major, minor and informational defects (with and without an item) do not fail the thresholds' ($res.off.thresholdsMet -and $res.on.thresholdsMet -and $res.off.criticalDefects -eq 0 -and $res.on.criticalDefects -eq 0 -and $res.defects.recordsEvaluated -eq 4)
    Set-Defects "8,critical (technical),,,corrupt library,x,y,rater-1"
    $res = Invoke-Aggregate $agg
    T 'defects: a valid critical defect without an item counts for both configurations' (-not $res.off.thresholdsMet -and -not $res.on.thresholdsMet)
    Assert-DefectsRejected 'defects: an unknown item identifier (1) is rejected, not ignored' "1,critical (musical),1,4,unusable,t,play,rater-1" 'unknown item'
    Assert-DefectsRejected 'defects: an unknown item identifier (Set 1) is rejected, not ignored' "1,critical (musical),Set 1,4,unusable,t,play,rater-1" 'unknown item'
    Assert-DefectsRejected 'defects: an item that is not in the sealed key (set-9) is rejected' "1,critical (musical),set-9,4,unusable,t,play,rater-1" 'unknown item'
    Assert-DefectsRejected 'defects: a misspelled severity (crtical (musical)) is rejected, not ignored' "1,crtical (musical),set-1,4,unusable,t,play,rater-1" 'unknown severity'
    Assert-DefectsRejected 'defects: an unsupported severity (blocker) is rejected, not treated as critical or dropped' "1,blocker,set-1,4,unusable,t,play,rater-1" 'unknown severity'
    Assert-DefectsRejected 'defects: a bare critical severity without its class is rejected' "1,critical,set-1,4,unusable,t,play,rater-1" 'unknown severity'
    Assert-DefectsRejected 'defects: a blank severity is rejected, not dropped' "1,,set-1,4,unusable,t,play,rater-1" 'required field'
    Assert-DefectsRejected 'defects: a blank description is rejected' "1,critical (musical),set-1,4,,t,play,rater-1" "required field 'description'"
    Assert-DefectsRejected 'defects: blank evidence and steps are rejected' "1,minor,set-1,4,small,,,rater-1" "required field 'evidence'"
    Assert-DefectsRejected 'defects: a blank id is rejected' ",minor,set-1,4,small,e,s,rater-1" "required field 'id'"
    Assert-DefectsRejected 'defects: a row with too many fields is rejected' "1,minor,set-1,4,small,e,s,rater-1,extra" 'fields instead of'
    Assert-DefectsRejected 'defects: a row with too few fields is rejected' "1,critical (musical),set-1,4,unusable" 'fields instead of'
    Assert-DefectsRejected 'defects: a CSV record with an unterminated quote is rejected' ("1,critical (musical),set-1,4,""unterminated,t,play,rater-1") 'malformed|fields instead of'
    Assert-DefectsRejected 'defects: a duplicate defect id is rejected' "1,minor,set-1,4,a,e,s,rater-1`n1,critical (musical),set-2,4,b,e,s,rater-1" 'duplicate defect id'
    Assert-DefectsRejected 'defects: an invalid record alongside a valid critical defect and otherwise passing scores is rejected, so no pass can be reported' "1,critical (musical),set-1,4,unusable,t,play,rater-1`n2,blocker,set-2,4,x,e,s,rater-1" 'unknown severity'
    Assert-DefectsRejected 'defects: an invalid record alongside only minor defects and otherwise passing scores gives no passing result' "1,minor,set-1,4,fine,e,s,rater-1`n2,critical (technical),Set 2 ,4,wrong,e,s,rater-1" 'unknown item'
    # B1: characters that culture-aware comparison ignores must not turn a critical severity into an accepted-but-uncounted one
    $nul = [string][char]0; $shy = [string][char]0xAD; $zwj = [string][char]0x200D; $zwnj = [string][char]0x200C; $wj = [string][char]0x2060; $feff = [string][char]0xFEFF
    Assert-DefectsRejected 'defects: a NUL inside the severity word is rejected (not equal to the canonical word)' ("1,crit${nul}ical (musical),set-1,4,unusable,t,play,rater-1") 'unknown severity'
    Assert-DefectsRejected 'defects: a soft hyphen inside the severity word is rejected' ("1,crit${shy}ical (musical),set-1,4,unusable,t,play,rater-1") 'unknown severity'
    Assert-DefectsRejected 'defects: a zero-width joiner inside the severity word is rejected' ("1,crit${zwj}ical (musical),set-1,4,unusable,t,play,rater-1") 'unknown severity'
    Assert-DefectsRejected 'defects: a zero-width non-joiner inside the severity word is rejected' ("1,critical (tech${zwnj}nical),set-1,4,unusable,t,play,rater-1") 'unknown severity'
    Assert-DefectsRejected 'defects: a word joiner inside the severity word is rejected' ("1,crit${wj}ical (musical),set-1,4,unusable,t,play,rater-1") 'unknown severity'
    Assert-DefectsRejected 'defects: a byte order mark inside the severity word is rejected' ("1,crit${feff}ical (musical),set-1,4,unusable,t,play,rater-1") 'unknown severity'
    Assert-DefectsRejected 'defects: a NUL inside an item label is rejected, not mapped to the clean label' ("1,critical (musical),set${nul}-1,4,unusable,t,play,rater-1") 'unknown item'
    Assert-DefectsRejected 'defects: a blank foundBy is rejected' "1,minor,set-1,4,small,e,s," "required field 'foundBy'"
    Assert-DefectsRejected 'defects: ids that differ only in case are duplicates' "A1,minor,set-1,4,a,e,s,rater-1`na1,minor,set-2,4,b,e,s,rater-1" 'duplicate defect id'
    # UTF-16 without a byte order mark would be read as UTF-8 with a NUL after every character: it must be rejected as a whole, never read as "valid"
    $csvText = "id,severity,item,position,description,evidence,steps,foundBy`n1,critical (musical),set-1,4,unusable transition,t=1,play,rater-1`n"
    foreach ($enc in @([Text.Encoding]::Unicode, [Text.Encoding]::BigEndianUnicode, [Text.Encoding]::UTF32)) {
        [IO.File]::WriteAllBytes((Join-Path $agg 'defects.csv'), $enc.GetBytes($csvText))
        $m = ''; try { [void](Invoke-Aggregate $agg) } catch { $m = $_.Exception.Message }
        $r = ConvertFrom-Json -InputObject (Get-Content (Join-Path $agg 'result.json') -Raw)
        T "defects: a $($enc.WebName) file without a byte order mark is rejected and gives no passing result" ($m -match '^REFUSED' -and -not $r.off.thresholdsMet -and -not $r.on.thresholdsMet -and $r.comparison.verdict -match 'NOT EVALUATED' -and $r.defects.validation -eq 'FAILED' -and (($r.defects.errors | Out-String) -match 'UTF-8')) $m
    }
    [IO.File]::WriteAllBytes((Join-Path $agg 'defects.csv'), ([Text.Encoding]::Unicode.GetPreamble() + [Text.Encoding]::Unicode.GetBytes($csvText)))
    $res = Invoke-Aggregate $agg
    T 'defects: UTF-16 with a byte order mark is read correctly and its critical defect counts' (-not $res.off.thresholdsMet -and $res.off.criticalDefects -eq 1 -and $res.off.defectValidation -eq 'passed')
    # dispatch level: the program itself must exit 1 on invalid defects and 0 on a valid file (a child PowerShell on the scratch fixture only)
    Set-Defects "1,blocker,set-1,4,x,e,s,rater-1"
    $null = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Aggregate $agg 2>&1; $exitInvalid = $LASTEXITCODE
    Set-Defects ''
    $null = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Aggregate $agg 2>&1; $exitValid = $LASTEXITCODE
    T 'defects: run as a program, -Aggregate exits 1 for invalid defect data and 0 for a valid file' ($exitInvalid -eq 1 -and $exitValid -eq 0) "invalid $exitInvalid, valid $exitValid"
    Write-TextFile (Join-Path $agg 'defects.csv') "id,severity,item,notes`n1,critical (musical),set-1,x"
    $m = ''; try { [void](Invoke-Aggregate $agg) } catch { $m = $_.Exception.Message }
    T 'defects: a wrong header is rejected' ($m -match '^REFUSED' -and $m -match 'header must be exactly')
    Write-TextFile (Join-Path $agg 'defects.csv') ''
    $m = ''; try { [void](Invoke-Aggregate $agg) } catch { $m = $_.Exception.Message }
    T 'defects: an empty file is rejected' ($m -match '^REFUSED' -and $m -match 'empty')
    Remove-Item -LiteralPath (Join-Path $agg 'defects.csv')
    $m = ''; try { [void](Invoke-Aggregate $agg) } catch { $m = $_.Exception.Message }
    $r = ConvertFrom-Json -InputObject (Get-Content (Join-Path $agg 'result.json') -Raw)
    T 'defects: a missing defects.csv is rejected (an absent file is not "no defects") and no threshold is met' ($m -match '^REFUSED' -and $m -match 'missing' -and -not $r.off.thresholdsMet -and -not $r.on.thresholdsMet)
    Set-Defects ''
    $res = Invoke-Aggregate $agg
    T 'defects: the original thresholds are unchanged after a valid file is restored (all scores 4: met for OFF and ON)' ($res.off.thresholdsMet -and $res.on.thresholdsMet -and $res.off.mean -eq 4 -and $res.comparison.nonInferiorityMet)
    Write-Forms { param($it, $d) 4 } 1
    $res = Invoke-Aggregate $agg
    T 'aggregate: a single rater is labelled provisional' ((Get-Content (Join-Path $agg 'result.md') -Raw) -match 'PROVISIONAL')
    $first = @(Get-ChildItem (Join-Path $agg 'forms') -File)[0]
    Write-TextFile $first.FullName "raterId,item,dimension,score,evidence`nrater-1,set-1,Track selection,,x"
    Refused 'aggregate: an empty score is refused' { Invoke-Aggregate $agg } 'is empty'
    Write-TextFile $first.FullName "raterId,item,dimension,score,evidence`nrater-1,set-1,Track selection,7,x"
    Refused 'aggregate: a score of 7 is refused' { Invoke-Aggregate $agg } 'from 1 to 5'
    T 'report: states that G7 is not evaluated' ((Get-ReportText ([ordered]@{ runId = 'x'; library = [ordered]@{ source = 's'; rows = 1; sha256 = 'h' } }) $out @()) -match 'NOT evaluated and NOT passed')
    $script:ApiHook = $null
    Say "self-test: $($script:stOk) passed, $($script:stBad) failed; scratch folder: $root"
    $script:SelfTestExit = $(if ($script:stBad -gt 0) { 1 } else { 0 })
}

# A tiny stand-in for the product API, used only by the self-test. It is NOT the product and proves nothing about it.
# It follows the documented contract: the export needs file locations, a set ends between the requested duration and the
# requested duration plus one track (the engine stops once the elapsed time reaches the request), a saved set counts once per
# track in the usage counts (GET /insights/library/tracks), and a Rediscovery request prefers tracks that are in at most one
# saved set. Defects (comma separated): short, nondeterministic, notapplied, import, http500, export422, nocapability, usagecounts,
# usageincomplete, drift (a regeneration at save time differs from the preview), putignored (PUT /sets/{id}/tracks changes nothing).
function New-FakeApi($Library, [string]$Defect = '') {
    $tracks = @{}; $sets = @{}; $callsSeen = @{ n = 0; previewed = $false }
    return {
        param($method, $path, $json)
        $callsSeen.n++
        $has = { param($d) (@($Defect -split ',') -contains $d) }
        $body = $null; if ($json -and $json.TrimStart().StartsWith('{')) { $body = $json | ConvertFrom-Json }
        $ok = { param($data) [pscustomobject]@{ Status = 200; Text = (@{ succeeded = $true; data = $data; error = $null } | ConvertTo-Json -Depth 20) } }
        $counts = { $m = @{}; foreach ($st in $sets.Values) { foreach ($t in $st.Tracks) { $m[[string]$t.trackId] = 1 + [int]$m[[string]$t.trackId] } }; return $m }
        $shape = { param($t, $position) [pscustomobject]@{ position = $position; trackId = $t.id; artist = $t.artist; title = $t.title; version = $t.version; durationSeconds = $t.durationSeconds; bpm = $t.bpm; musicalKey = $t.musicalKey; energy = $t.energy; sourceUrl = $t.sourceUrl } }
        if ((& $has 'http500') -and $path -like '/api/v1/sets/journeys*') { return [pscustomobject]@{ Status = 500; Text = '{"code":"boom"}' } }
        if ((& $has 'export422') -and $path -like '*/export?*') { return [pscustomobject]@{ Status = 422; Text = '{"code":"export_no_file_locations"}' } }
        if ($path -eq '/api/v1/capabilities') { $f = @('rediscovery', 'setJourneys', 'setHealth', 'setEligibility'); if (& $has 'nocapability') { $f = @('setJourneys') }; return & $ok @{ enabledFeatures = $f } }
        if ($path -like '/api/v1/imports/rekordbox*') {
            $doc = New-Object Xml.XmlDocument; $doc.LoadXml($json)
            $created = 0; $dups = 0
            foreach ($t in @($doc.SelectNodes('/DJ_PLAYLISTS/COLLECTION/TRACK'))) {
                $k = ($t.GetAttribute('Artist') + '|' + $t.GetAttribute('Name') + '|' + $t.GetAttribute('Mix')).ToLowerInvariant()
                if ($tracks.ContainsKey($k)) { $dups++; continue }
                $energy = $null; if ($t.GetAttribute('Comments') -match 'Energy (\d+)') { $energy = [int]$Matches[1] }
                $tracks[$k] = [pscustomobject]@{ id = [Guid]::NewGuid().ToString(); artist = $t.GetAttribute('Artist'); title = $t.GetAttribute('Name'); version = $t.GetAttribute('Mix'); durationSeconds = [int]$t.GetAttribute('TotalTime'); bpm = [double]$t.GetAttribute('AverageBpm'); musicalKey = $t.GetAttribute('Tonality'); energy = $energy; genre = $t.GetAttribute('Genre'); sourceUrl = $t.GetAttribute('Location') }
                $created++
            }
            if (& $has 'import') { $created-- }
            return & $ok @{ createdCount = $created; skippedDuplicateCount = $dups; skippedInvalidCount = 0 }
        }
        if ($path -like '/api/v1/tracks*') { $all = @($tracks.Values | Sort-Object id); $p = [int]([regex]::Match($path, 'pageNumber=(\d+)').Groups[1].Value); return & $ok @{ items = @($all | Select-Object -Skip (($p - 1) * 100) -First 100); pageNumber = $p; totalPages = [Math]::Ceiling($all.Count / 100) } }
        if ($path -like '/api/v1/insights/library/tracks*') {
            $cm = & $counts; $all = @($tracks.Values | Sort-Object id); $p = [int]([regex]::Match($path, 'pageNumber=(\d+)').Groups[1].Value)
            $extra = $(if (& $has 'usagecounts') { 1 } else { 0 })
            $items = @($all | Select-Object -Skip (($p - 1) * 100) -First 100 | ForEach-Object { [pscustomobject]@{ trackId = $_.id; allTimeSavedSetCount = ([int]$cm[$_.id] + $extra); status = $(if ([int]$cm[$_.id] -eq 0) { 'neverUsed' } else { 'active' }) } })
            return & $ok @{ tracks = @{ items = $items; pageNumber = $p; totalPages = [Math]::Ceiling($all.Count / 100) }; integrity = @{ complete = (-not ((& $has 'usageincomplete') -or ((& $has 'usageincompleteafter') -and $callsSeen.previewed))) } }
        }
        if ($path -eq '/api/v1/sets/eligibility') { $n = @($tracks.Values | Where-Object { $_.genre -eq $body.genre -and $_.bpm -ge $body.minBpm -and $_.bpm -le $body.maxBpm }).Count; return & $ok @{ libraryCount = $tracks.Count; eligibleCount = $n; steps = @() } }
        $gen = {
            param($b, $name)
            $cm = & $counts
            $pool = @($tracks.Values | Where-Object { $_.genre -eq $b.genre -and $null -ne $_.bpm -and $_.bpm -ge $b.minBpm -and $_.bpm -le $b.maxBpm -and ($b.excludedTrackIds -notcontains $_.id) } | Sort-Object id)
            $matchN = @($pool | Where-Object { [int]$cm[$_.id] -le 1 }).Count
            if (Get-Prop $b 'rediscovery') { $pool = @($pool | Sort-Object { [int]$cm[$_.id] -gt 1 }, id) }
            $sel = New-Object Collections.Generic.List[object]; $sum = 0
            foreach ($t in $pool) { if ($sum -ge $b.durationSeconds) { break }; if (($sum + $t.durationSeconds) -gt ($b.durationSeconds * 1.1)) { continue }; $sel.Add((& $shape $t ($sel.Count + 1))); $sum += $t.durationSeconds }
            if (& $has 'short') { while ($sum -gt 2000 -and $sel.Count -gt 1) { $sum -= $sel[$sel.Count - 1].durationSeconds; $sel.RemoveAt($sel.Count - 1) } }
            if ((& $has 'nondeterministic') -and $name -eq '' -and $callsSeen.n % 2 -eq 0 -and $sel.Count -gt 1) { $sel.Reverse() }
            if ((& $has 'drift') -and $name -like 'acc-?-*' -and $sel.Count -gt 1) { $sum -= $sel[$sel.Count - 1].durationSeconds; $sel.RemoveAt($sel.Count - 1) }
            $red = $null
            if (Get-Prop $b 'rediscovery') {
                $st = 'applied'; $why = $null; if (& $has 'notapplied') { $st = 'notApplied'; $why = 'noMatchingTracks' }
                $red = [pscustomobject]@{ status = $st; reason = $why; basis = 'savedSets'; message = 'mock'; matchingEligibleTracks = $matchN; selectedTracks = [Math]::Min(3, $sel.Count); healthScore = 80; ordinaryHealthScore = 82 }
            }
            return [pscustomobject]@{ Tracks = $sel.ToArray(); Duration = $sum; Red = $red }
        }
        if ($path -eq '/api/v1/sets/journeys') { $callsSeen.previewed = $true; $g = & $gen $body ''; if (& $has 'contaminate') { $sets[[Guid]::NewGuid().ToString()] = $g }; return & $ok @{ drafts = @([pscustomobject]@{ variant = 'best'; label = 'Best match'; tracks = $g.Tracks; durationSeconds = $g.Duration; healthScore = 80; healthGrade = 'good'; rediscovery = $g.Red }) } }
        if ($path -eq '/api/v1/sets/generate') {
            $g = & $gen $body.requirements ([string]$body.name); $id = [Guid]::NewGuid().ToString(); $sets[$id] = $g
            return & $ok @{ id = $id; name = $body.name; revision = 1; tracks = $g.Tracks; durationSeconds = $g.Duration }
        }
        if ($method -eq 'PUT' -and $path -match '^/api/v1/sets/([0-9a-f-]+)/tracks$') {
            $g = $sets[$Matches[1]]
            if (-not (& $has 'putignored')) {
                $new = New-Object Collections.Generic.List[object]; $sum = 0
                foreach ($tid in @($body.orderedTrackIds)) { $t = @($tracks.Values | Where-Object { $_.id -eq [string]$tid })[0]; $new.Add((& $shape $t ($new.Count + 1))); $sum += $t.durationSeconds }
                $g.Tracks = $new.ToArray(); $g.Duration = $sum
            }
            return & $ok @{ id = $Matches[1]; revision = 2; tracks = $g.Tracks; durationSeconds = $g.Duration }
        }
        if ($path -match '^/api/v1/sets/([0-9a-f-]+)/health') { $g = $sets[$Matches[1]]; $tr = @(); for ($i = 1; $i -lt $g.Tracks.Count; $i++) { $tr += [pscustomobject]@{ position = $i + 1; flags = @() } }; return & $ok @{ score = 80; transitions = $tr } }
        if ($path -match '^/api/v1/sets/([0-9a-f-]+)/export\?format=(m3u8|rekordbox)') {
            $g = $sets[$Matches[1]]; $fmt = $Matches[2]
            $loc = { param($u) ([string]$u) -replace '^file://localhost', '' }
            if ($fmt -eq 'm3u8') { $c = "#EXTM3U`n" + ((@($g.Tracks | ForEach-Object { "#EXTINF:$($_.durationSeconds),$($_.artist) - $($_.title)`n$(& $loc $_.sourceUrl)" })) -join "`n") + "`n" }
            else { $c = '<?xml version="1.0"?><DJ_PLAYLISTS><COLLECTION Entries="' + $g.Tracks.Count + '">' + ((@($g.Tracks | ForEach-Object { "<TRACK TrackID=""$($_.position)"" Name=""$($_.title)"" Location=""$($_.sourceUrl)""/>" })) -join '') + '</COLLECTION><PLAYLISTS><NODE Name="ROOT" Type="0"/></PLAYLISTS></DJ_PLAYLISTS>' }
            return & $ok @{ format = $fmt; content = $c; includedCount = $g.Tracks.Count; skippedTracks = @() }
        }
        return [pscustomobject]@{ Status = 404; Text = '{"code":"not_found"}' }
    }.GetNewClosure()
}

# ------------------------------------------------------------------------------------------------ dispatch
$modes = @($Run, $GenerateDatasetOnly, $SelfTest, [bool]$Aggregate) | Where-Object { $_ }
if (@($modes).Count -eq 0) { Get-Help $PSCommandPath -Detailed | Out-String | Write-Output; exit 0 }
if (@($modes).Count -gt 1) { [Console]::Out.WriteLine('REFUSED: choose exactly one mode.'); exit 1 }
try {
    if ($SelfTest) { [void](Invoke-SelfTest); exit $script:SelfTestExit }
    if ($GenerateDatasetOnly) {
        $root = Assert-EvidenceRoot $EvidenceRoot
        $scenFile = $(if ($ScenariosFile) { $ScenariosFile } else { Join-Path $script:Repository 'samples\dj-acceptance\scenarios.json' })
        $lib = New-SyntheticLibrary (Read-Scenarios $scenFile)
        $dir = Join-Path $root 'dataset'; if (Test-Path -LiteralPath $dir) { Stop-Acceptance 'the dataset folder already exists' }
        Write-TextFile (Join-Path $dir 'library.xml') $lib.Xml; Write-TextFile (Join-Path $dir 'library.sha256') ($lib.Sha256 + " *library.xml")
        Say "dataset written to $dir; rows $($lib.Rows.Count); SHA-256 $($lib.Sha256)"; exit 0
    }
    if ($Aggregate) { $r = Invoke-Aggregate ([IO.Path]::GetFullPath($Aggregate)); Say "result written to $Aggregate\result.md"; exit 0 }
    if ($Run) { [void](Invoke-LiveRun); exit $script:LiveExit }
}
catch {
    $m = Hide-Secret $_.Exception.Message
    [Console]::Out.WriteLine($(if ($m -match '^REFUSED') { $m } else { "ERROR (script line $($_.InvocationInfo.ScriptLineNumber)): $m" }))
    if ($env:DJACC_TRACE) { [Console]::Out.WriteLine((Hide-Secret $_.ScriptStackTrace)) }
    exit $(if ($m -match '^REFUSED') { 1 } else { 2 })
}
