using System.Text;
using System.Text.Json;

namespace MixPilot.Domain;

// Saved-set usage analytics (MP-INSIGHT-001). Everything here is derived from the owner's library and saved-set history:
// a track appearing in a saved set is planned usage, never evidence that it was played.

public enum InsightScope { Eligible, Approved }
public enum TrackUsageStatus { NeverUsed, Forgotten, Active }
public enum UnreadablePlanReason { InvalidJson, MissingTracks, InvalidTrackId, MissingCountedVersion }
public enum InsightTrackFilter { All, NeverUsed, RecentlyImportedNeverUsed, OlderNeverUsed, Forgotten, Active, Used }
public enum InsightTrackSortKey { ImportedAt, AllTimeSavedSetCount, SelectedPeriodSavedSetCount, LastSavedSetAt, Artist, Title }

/// <summary>Resolved request: asOf is the calculation reference time, not a reconstruction of past database state.</summary>
public sealed record InsightParameters(InsightScope Scope, DateTimeOffset AsOf, DateTimeOffset? From, DateTimeOffset? To,
    int ForgottenDays, int RecentImportDays)
{
    public bool PeriodSelected => From is not null || To is not null;
    /// <summary>Half-open period [From, To); an omitted bound is open.</summary>
    public bool InPeriod(DateTimeOffset date) => (From is null || date >= From) && (To is null || date < To);
    public DateTimeOffset ForgottenBefore => AsOf.AddDays(-ForgottenDays);
    public DateTimeOffset RecentlyImportedFrom => AsOf.AddDays(-RecentImportDays);
}

public sealed record InsightTrack(Guid Id, string Artist, string Title, string Version, string Genre, string Subgenre,
    DateTimeOffset ImportedAt)
{
    public string ArtistKey { get; } = LibraryInsights.Key(Artist);
    public string TitleKey { get; } = LibraryInsights.Key(Title);
    public string GenreKey { get; } = LibraryInsights.Key(Genre);
    public string SubgenreKey { get; } = LibraryInsights.Key(Subgenre);
    public string ArtistDisplay { get; } = LibraryInsights.Collapse(Artist);
    public string GenreDisplay { get; } = LibraryInsights.Collapse(Genre);
    public string SubgenreDisplay { get; } = LibraryInsights.Collapse(Subgenre);
}

/// <summary>One saved set with only its counted version. A null version means the counted version does not exist.</summary>
public sealed record CountedSet(Guid SetId, int? ApprovedVersion, int? VersionNumber, DateTimeOffset? VersionCreatedAt, string? PlanJson);

public sealed record InsightActivity(int SetsCreated, int MusicalVersionsCreated, int SubsequentMusicalVersionsCreated, int FirstApprovalsRecorded);

public sealed record PlanRead(UnreadablePlanReason? Failure, IReadOnlyList<Guid> TrackIds)
{
    public bool Readable => Failure is null;
}

/// <summary>Reads only the distinct track ids of a stored plan. Tolerates older shapes (missing optional properties, extra
/// properties, any property-name case, an empty track list); anything else is reported, never treated as an empty set.</summary>
public static class PlanTrackReader
{
    private static readonly PlanRead Invalid = new(UnreadablePlanReason.InvalidJson, []);
    private static readonly PlanRead NoTracks = new(UnreadablePlanReason.MissingTracks, []);
    private static readonly PlanRead BadId = new(UnreadablePlanReason.InvalidTrackId, []);

    public static PlanRead Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Invalid;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !TryProperty(document.RootElement, "Tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Array) return NoTracks;
            var ids = new List<Guid>(tracks.GetArrayLength());
            var seen = new HashSet<Guid>();
            foreach (var item in tracks.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryProperty(item, "Track", out var track) ||
                    track.ValueKind != JsonValueKind.Object || !TryProperty(track, "Id", out var id) ||
                    id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var guid) || guid == Guid.Empty) return BadId;
                if (seen.Add(guid)) ids.Add(guid);
            }
            return new(null, ids);
        }
        catch (JsonException) { return Invalid; }
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
        value = default;
        return false;
    }
}

public sealed record InsightIntegrity(bool Complete, int UnreadableCountedVersionCount, IReadOnlyList<Guid> UnreadableSetIds,
    bool UnreadableSetIdsTruncated, IReadOnlyDictionary<UnreadablePlanReason, int> Reasons)
{
    public const int MaximumListedSets = 20;
}

public sealed record TrackUsage(InsightTrack Track, int AllTimeSavedSetCount, int? SelectedPeriodSavedSetCount,
    DateTimeOffset? LastSavedSetAt, TrackUsageStatus Status, bool RecentlyImported);

public sealed record MetricSet(int Appearances, int DistinctSets, int DistinctTracks);
public sealed record MetadataValueUsage(string Value, MetricSet AllTime, MetricSet? SelectedPeriod);
/// <summary>Values ranked by appearances in the ranking basis; <c>Unspecified</c> is reported separately and never ranked.</summary>
public sealed record MetadataUsage(IReadOnlyList<MetadataValueUsage> Ranked, MetadataValueUsage Unspecified);

public sealed record LibrarySetCounts(int InScope, int Readable, int Approved, int? SelectedPeriod);

/// <summary>All-time and selected-period saved-set usage of the current library. When <see cref="IsAuthoritative"/> is false
/// at least one counted plan was unreadable and every usage-derived result is provisional.</summary>
public sealed record LibraryUsage(InsightParameters Parameters, IReadOnlyList<TrackUsage> Tracks, LibrarySetCounts Sets,
    int UnresolvedTrackReferenceCount, InsightIntegrity Integrity, MetadataUsage Artists, MetadataUsage Genres, MetadataUsage Subgenres)
{
    public bool IsAuthoritative => Integrity.Complete;
    public bool RankByPeriod => Parameters.PeriodSelected;
    public int UsedTrackCount => Tracks.Count(t => t.AllTimeSavedSetCount > 0);
    public int? UsedTrackCountInPeriod => RankByPeriod ? Tracks.Count(t => t.SelectedPeriodSavedSetCount > 0) : null;
    public int Count(TrackUsageStatus status, bool? recentlyImported = null) =>
        Tracks.Count(t => t.Status == status && (recentlyImported is null || t.RecentlyImported == recentlyImported));
    /// <summary>Ranking basis count: selected period when one is selected, otherwise all-time.</summary>
    public int BasisCount(TrackUsage usage) => RankByPeriod ? usage.SelectedPeriodSavedSetCount ?? 0 : usage.AllTimeSavedSetCount;
}

public static class LibraryInsights
{
    public const int MinimumSavedSetsForMostUsed = 2;

    /// <summary>Trim, collapse inner whitespace and upper-case with the invariant culture. Blank stays blank (Unspecified).</summary>
    public static string Key(string? value) => Collapse(value).ToUpperInvariant();

    public static string Collapse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = new StringBuilder(value.Length);
        bool space = false;
        foreach (char c in value.Trim())
        {
            if (char.IsWhiteSpace(c)) { space = true; continue; }
            if (space) { text.Append(' '); space = false; }
            text.Append(c);
        }
        return text.ToString();
    }

    public static IReadOnlyList<TrackUsage> MostUsed(LibraryUsage usage) => usage.Tracks
        .Where(t => usage.BasisCount(t) >= MinimumSavedSetsForMostUsed)
        .OrderByDescending(usage.BasisCount).ThenByDescending(t => t.LastSavedSetAt, Comparer<DateTimeOffset?>.Default)
        .ThenBy(t => t.Track.ArtistKey, StringComparer.Ordinal).ThenBy(t => t.Track.TitleKey, StringComparer.Ordinal)
        .ThenBy(t => t.Track.Id).ToArray();

    public static IReadOnlyList<TrackUsage> Select(LibraryUsage usage, InsightTrackFilter filter,
        InsightTrackSortKey? sortBy, bool? descending)
    {
        var rows = usage.Tracks.Where(t => filter switch
        {
            InsightTrackFilter.NeverUsed => t.Status == TrackUsageStatus.NeverUsed,
            InsightTrackFilter.RecentlyImportedNeverUsed => t.Status == TrackUsageStatus.NeverUsed && t.RecentlyImported,
            InsightTrackFilter.OlderNeverUsed => t.Status == TrackUsageStatus.NeverUsed && !t.RecentlyImported,
            InsightTrackFilter.Forgotten => t.Status == TrackUsageStatus.Forgotten,
            InsightTrackFilter.Active => t.Status == TrackUsageStatus.Active,
            InsightTrackFilter.Used => t.Status != TrackUsageStatus.NeverUsed,
            _ => true
        });
        IOrderedEnumerable<TrackUsage> ordered;
        if (sortBy is null)
            ordered = filter switch
            {
                InsightTrackFilter.Forgotten => rows.OrderBy(t => t.LastSavedSetAt, Comparer<DateTimeOffset?>.Default),
                InsightTrackFilter.Active or InsightTrackFilter.Used => rows.OrderByDescending(t => t.AllTimeSavedSetCount)
                    .ThenByDescending(t => t.LastSavedSetAt, Comparer<DateTimeOffset?>.Default),
                _ => rows.OrderByDescending(t => t.Track.ImportedAt)
            };
        else
        {
            bool desc = descending ?? sortBy is InsightTrackSortKey.ImportedAt or InsightTrackSortKey.AllTimeSavedSetCount
                or InsightTrackSortKey.SelectedPeriodSavedSetCount;
            ordered = sortBy switch
            {
                InsightTrackSortKey.AllTimeSavedSetCount => Order(rows, t => t.AllTimeSavedSetCount, desc),
                InsightTrackSortKey.SelectedPeriodSavedSetCount => Order(rows, t => t.SelectedPeriodSavedSetCount ?? 0, desc),
                InsightTrackSortKey.LastSavedSetAt => desc ? rows.OrderByDescending(t => t.LastSavedSetAt, Comparer<DateTimeOffset?>.Default)
                    : rows.OrderBy(t => t.LastSavedSetAt, Comparer<DateTimeOffset?>.Default),
                InsightTrackSortKey.Artist => OrderText(rows, t => t.Track.ArtistKey, desc),
                InsightTrackSortKey.Title => OrderText(rows, t => t.Track.TitleKey, desc),
                _ => Order(rows, t => t.Track.ImportedAt, desc)
            };
        }
        return ordered.ThenBy(t => t.Track.ArtistKey, StringComparer.Ordinal).ThenBy(t => t.Track.TitleKey, StringComparer.Ordinal)
            .ThenBy(t => t.Track.Id).ToArray();
    }

    private static IOrderedEnumerable<TrackUsage> Order<T>(IEnumerable<TrackUsage> rows, Func<TrackUsage, T> key, bool descending) =>
        descending ? rows.OrderByDescending(key) : rows.OrderBy(key);
    private static IOrderedEnumerable<TrackUsage> OrderText(IEnumerable<TrackUsage> rows, Func<TrackUsage, string> key, bool descending) =>
        descending ? rows.OrderByDescending(key, StringComparer.Ordinal) : rows.OrderBy(key, StringComparer.Ordinal);
}

/// <summary>Accumulates a single pass over counted sets. No JSON text is retained; only per-track counters and per-value tallies.</summary>
public sealed class LibraryUsageBuilder
{
    private sealed class FieldTally
    {
        public int AppAll, AppPeriod, SetsAll, SetsPeriod, TracksAll, TracksPeriod;
    }

    private readonly InsightParameters parameters;
    private readonly IReadOnlyList<InsightTrack> tracks;
    private readonly Dictionary<Guid, int> index;
    private readonly int[] allTime;
    private readonly int[] period;
    private readonly DateTimeOffset?[] last;
    private readonly Dictionary<string, FieldTally>[] fields = [new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal)];
    private readonly HashSet<string>[] setKeys = [new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal)];
    private readonly HashSet<Guid> unresolved = [];
    private readonly List<Guid> unreadable = [];
    private readonly Dictionary<UnreadablePlanReason, int> reasons = [];
    private int inScope, readable, approved, inPeriod;

    public LibraryUsageBuilder(InsightParameters parameters, IReadOnlyList<InsightTrack> tracks)
    {
        this.parameters = parameters;
        this.tracks = tracks;
        index = new(tracks.Count);
        for (int i = 0; i < tracks.Count; i++) index[tracks[i].Id] = i;
        allTime = new int[tracks.Count]; period = new int[tracks.Count]; last = new DateTimeOffset?[tracks.Count];
    }

    private static string KeyOf(InsightTrack track, int field) => field switch { 0 => track.ArtistKey, 1 => track.GenreKey, _ => track.SubgenreKey };

    public void AddSet(CountedSet set)
    {
        inScope++;
        if (set.ApprovedVersion is not null) approved++;
        PlanRead plan = set.VersionNumber is null || set.VersionCreatedAt is null
            ? new(UnreadablePlanReason.MissingCountedVersion, []) : PlanTrackReader.Read(set.PlanJson);
        if (!plan.Readable)
        {
            unreadable.Add(set.SetId);
            reasons[plan.Failure!.Value] = reasons.GetValueOrDefault(plan.Failure.Value) + 1;
            return;
        }
        readable++;
        var date = set.VersionCreatedAt!.Value;
        bool selected = parameters.PeriodSelected && parameters.InPeriod(date);
        if (selected) inPeriod++;
        foreach (var keys in setKeys) keys.Clear();
        foreach (var id in plan.TrackIds)
        {
            if (!index.TryGetValue(id, out int i)) { unresolved.Add(id); continue; }
            allTime[i]++;
            if (last[i] is null || date > last[i]) last[i] = date;
            if (selected) period[i]++;
            for (int f = 0; f < 3; f++)
            {
                string key = KeyOf(tracks[i], f);
                if (!fields[f].TryGetValue(key, out var tally)) fields[f][key] = tally = new();
                tally.AppAll++;
                if (selected) tally.AppPeriod++;
                if (setKeys[f].Add(key)) { tally.SetsAll++; if (selected) tally.SetsPeriod++; }
            }
        }
    }

    public LibraryUsage Build()
    {
        var usages = new TrackUsage[tracks.Count];
        var spelling = new[] { new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal),
            new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal), new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal) };
        for (int i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            bool recent = track.ImportedAt >= parameters.RecentlyImportedFrom;
            var status = allTime[i] == 0 ? TrackUsageStatus.NeverUsed
                : last[i] < parameters.ForgottenBefore ? TrackUsageStatus.Forgotten : TrackUsageStatus.Active;
            usages[i] = new(track, allTime[i], parameters.PeriodSelected ? period[i] : null, last[i], status, recent);
            int basis = parameters.PeriodSelected ? period[i] : allTime[i];
            for (int f = 0; f < 3; f++)
            {
                string key = KeyOf(track, f);
                if (allTime[i] > 0) fields[f][key].TracksAll++;
                if (period[i] > 0) fields[f][key].TracksPeriod++;
                if (basis == 0 || key.Length == 0) continue;
                string display = f switch { 0 => track.ArtistDisplay, 1 => track.GenreDisplay, _ => track.SubgenreDisplay };
                if (!spelling[f].TryGetValue(key, out var counts)) spelling[f][key] = counts = new(StringComparer.Ordinal);
                counts[display] = counts.GetValueOrDefault(display) + 1;
            }
        }
        MetadataUsage Field(int f)
        {
            MetricSet All(FieldTally t) => new(t.AppAll, t.SetsAll, t.TracksAll);
            MetricSet? Period(FieldTally t) => parameters.PeriodSelected ? new(t.AppPeriod, t.SetsPeriod, t.TracksPeriod) : null;
            var ranked = fields[f].Where(pair => pair.Key.Length > 0 &&
                    (parameters.PeriodSelected ? pair.Value.AppPeriod : pair.Value.AppAll) > 0)
                .Select(pair => (pair.Key, Tally: pair.Value))
                .OrderByDescending(x => parameters.PeriodSelected ? x.Tally.AppPeriod : x.Tally.AppAll)
                .ThenByDescending(x => parameters.PeriodSelected ? x.Tally.SetsPeriod : x.Tally.SetsAll)
                .ThenByDescending(x => parameters.PeriodSelected ? x.Tally.TracksPeriod : x.Tally.TracksAll)
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new MetadataValueUsage(
                    spelling[f][x.Key].OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal).First().Key,
                    All(x.Tally), Period(x.Tally))).ToArray();
            var unspecified = fields[f].TryGetValue("", out var blank) ? blank : new();
            return new(ranked, new("Unspecified", All(unspecified), Period(unspecified)));
        }
        var ids = unreadable.Order().Take(InsightIntegrity.MaximumListedSets).ToArray();
        var integrity = new InsightIntegrity(unreadable.Count == 0, unreadable.Count, ids,
            unreadable.Count > ids.Length, new Dictionary<UnreadablePlanReason, int>(reasons));
        return new(parameters, usages, new(inScope, readable, approved, parameters.PeriodSelected ? inPeriod : null),
            unresolved.Count, integrity, Field(0), Field(1), Field(2));
    }
}
