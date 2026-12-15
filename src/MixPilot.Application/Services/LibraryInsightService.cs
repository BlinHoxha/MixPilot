using System.Globalization;
using System.Text.RegularExpressions;
using Framework.Contracts.Pagination;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application.Services;

/// <summary>Saved-set usage analytics. A track in a saved set is planned usage, never evidence that it was played.</summary>
public sealed partial class LibraryInsightService(ILibraryInsightsRepository repository, TimeProvider clock) : ILibraryInsightService
{
    public const int BatchSize = 100;
    public const string Basis = "savedSets";
    private const int MaximumSpanDays = 3650;
    private static readonly string[] SummaryProvisional =
        ["usageCounts", "utilization", "classification", "mostUsedTracks", "metadataRankings", "unresolvedTrackReferences"];
    private static readonly string[] TracksProvisional = ["usageCounts", "classification"];
    private static readonly string[] IncompleteCodes = ["unreadable_counted_plans", "provisional_results"];

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,7})?)?(Z|[+-]\d{2}:\d{2})$")]
    private static partial Regex Iso8601WithOffset();

    private static RuleViolation Invalid(string message) => new("validation_failed", message, 400);

    public InsightParameters Resolve(LibraryInsightQuery query)
    {
        var asOf = clock.GetUtcNow().ToUniversalTime();
        var from = Bound(query.From, "from");
        var to = Bound(query.To, "to");
        if (from is not null && from > asOf) throw Invalid("from must not be in the future.");
        if (from is not null && to is not null)
        {
            if (from >= to) throw Invalid("from must be earlier than to.");
            if ((to.Value - from.Value).TotalDays > MaximumSpanDays) throw Invalid($"The period cannot exceed {MaximumSpanDays} days.");
        }
        return new(query.Scope == LibraryInsightScope.Approved ? InsightScope.Approved : InsightScope.Eligible, asOf, from, to,
            query.ForgottenDays, query.RecentImportDays);
    }

    private static DateTimeOffset? Bound(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (!Iso8601WithOffset().IsMatch(text) ||
            !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            throw Invalid($"{name} must be an ISO 8601 timestamp with Z or an explicit UTC offset.");
        return value.ToUniversalTime();
    }

    public async Task<LibraryUsage> GetUsage(InsightParameters parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tracks = await repository.GetTracks(ct);
        var builder = new LibraryUsageBuilder(parameters, tracks);
        await foreach (var set in repository.StreamCountedSets(parameters.Scope, BatchSize, ct)) builder.AddSet(set);
        return builder.Build();
    }

    public async Task<LibraryInsightsSummaryResponse> Summary(LibraryInsightSummaryQuery query, CancellationToken ct)
    {
        var parameters = Resolve(query);
        var usage = await GetUsage(parameters, ct);
        var all = await repository.CountActivity(null, null, ct);
        var inPeriod = parameters.PeriodSelected ? await repository.CountActivity(parameters.From, parameters.To, ct) : null;
        int trackCount = usage.Tracks.Count;
        InsightUsedFigures Used(int used) => new(used, trackCount == 0 ? 0 : (double)used / trackCount);
        var mostUsed = LibraryInsights.MostUsed(usage).Take(query.Top).Select(t => new InsightMostUsedTrack(t.Track.Id, t.Track.Artist,
            t.Track.Title, t.Track.Genre, t.Track.Subgenre, t.AllTimeSavedSetCount, t.SelectedPeriodSavedSetCount,
            t.LastSavedSetAt?.ToUniversalTime())).ToArray();
        return new(parameters.AsOf, Basis, query.Scope, new(query.ForgottenDays, query.RecentImportDays, query.Top), Period(parameters),
            new(all.SetsCreated, usage.Sets.InScope, usage.Sets.Readable, usage.Sets.Approved, usage.Sets.SelectedPeriod),
            new(trackCount, Used(usage.UsedTrackCount), usage.UsedTrackCountInPeriod is { } periodUsed ? Used(periodUsed) : null),
            new(usage.Count(TrackUsageStatus.NeverUsed), usage.Count(TrackUsageStatus.NeverUsed, true),
                usage.Count(TrackUsageStatus.NeverUsed, false), usage.Count(TrackUsageStatus.Forgotten), usage.Count(TrackUsageStatus.Active)),
            usage.UnresolvedTrackReferenceCount,
            new(Counts(all), inPeriod is null ? null : Counts(inPeriod)),
            new(usage.RankByPeriod ? InsightRankingBasis.SelectedPeriod : InsightRankingBasis.AllTime, LibraryInsights.MinimumSavedSetsForMostUsed),
            mostUsed, Ranking(usage.Artists, query.Top), Ranking(usage.Genres, query.Top), Ranking(usage.Subgenres, query.Top),
            Integrity(usage.Integrity, SummaryProvisional), Warnings(usage.Integrity));
    }

    public async Task<LibraryInsightTracksResponse> Tracks(LibraryInsightTracksQuery query, CancellationToken ct)
    {
        var parameters = Resolve(query);
        if (query.SortBy == InsightTrackSort.SelectedPeriodSavedSetCount && !parameters.PeriodSelected)
            throw Invalid("sortBy selectedPeriodSavedSetCount requires from or to.");
        var usage = await GetUsage(parameters, ct);
        var rows = LibraryInsights.Select(usage, Filter(query.Status), query.SortBy is { } sort ? Sort(sort) : null,
            query.Direction is { } direction ? direction == OrderDirection.Desc : null);
        var page = rows.Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize).Select(t => new InsightTrackResponse(
            t.Track.Id, t.Track.Artist, t.Track.Title, t.Track.Version, t.Track.Genre, t.Track.Subgenre, t.Track.ImportedAt.ToUniversalTime(),
            t.Status switch { TrackUsageStatus.NeverUsed => InsightTrackStatus.NeverUsed, TrackUsageStatus.Forgotten => InsightTrackStatus.Forgotten,
                _ => InsightTrackStatus.Active }, t.RecentlyImported, t.AllTimeSavedSetCount, t.SelectedPeriodSavedSetCount,
            t.LastSavedSetAt?.ToUniversalTime())).ToArray();
        return new(parameters.AsOf, Basis, query.Scope, new(query.ForgottenDays, query.RecentImportDays, null), Period(parameters),
            Integrity(usage.Integrity, TracksProvisional), Warnings(usage.Integrity),
            PageResponse<InsightTrackResponse>.Create(page, query.PageNumber, query.PageSize, rows.Count));
    }

    private static InsightTrackFilter Filter(InsightTrackStatusFilter status) => status switch
    {
        InsightTrackStatusFilter.NeverUsed => InsightTrackFilter.NeverUsed,
        InsightTrackStatusFilter.RecentlyImportedNeverUsed => InsightTrackFilter.RecentlyImportedNeverUsed,
        InsightTrackStatusFilter.OlderNeverUsed => InsightTrackFilter.OlderNeverUsed,
        InsightTrackStatusFilter.Forgotten => InsightTrackFilter.Forgotten,
        InsightTrackStatusFilter.Active => InsightTrackFilter.Active,
        InsightTrackStatusFilter.Used => InsightTrackFilter.Used,
        _ => InsightTrackFilter.All
    };

    private static InsightTrackSortKey Sort(InsightTrackSort sort) => sort switch
    {
        InsightTrackSort.AllTimeSavedSetCount => InsightTrackSortKey.AllTimeSavedSetCount,
        InsightTrackSort.SelectedPeriodSavedSetCount => InsightTrackSortKey.SelectedPeriodSavedSetCount,
        InsightTrackSort.LastSavedSetAt => InsightTrackSortKey.LastSavedSetAt,
        InsightTrackSort.Artist => InsightTrackSortKey.Artist,
        InsightTrackSort.Title => InsightTrackSortKey.Title,
        _ => InsightTrackSortKey.ImportedAt
    };

    private static InsightPeriodResponse Period(InsightParameters parameters) => new(parameters.PeriodSelected, parameters.From, parameters.To);
    private static InsightActivityCounts Counts(InsightActivity activity) => new(activity.SetsCreated, activity.MusicalVersionsCreated,
        activity.SubsequentMusicalVersionsCreated, activity.FirstApprovalsRecorded);
    private static InsightMetricSet Metrics(MetricSet metrics) => new(metrics.Appearances, metrics.DistinctSets, metrics.DistinctTracks);
    private static InsightMetadataRanking Ranking(MetadataUsage usage, int top) => new(usage.Ranked.Take(top).Select(item =>
        new InsightMetadataValue(item.Value, Metrics(item.AllTime), item.SelectedPeriod is null ? null : Metrics(item.SelectedPeriod))).ToArray(),
        new(Metrics(usage.Unspecified.AllTime), usage.Unspecified.SelectedPeriod is null ? null : Metrics(usage.Unspecified.SelectedPeriod)));

    private static InsightIntegrityResponse Integrity(InsightIntegrity integrity, string[] provisional) => new(integrity.Complete,
        integrity.UnreadableCountedVersionCount, integrity.UnreadableSetIds, integrity.UnreadableSetIdsTruncated,
        new(integrity.Reasons.GetValueOrDefault(UnreadablePlanReason.InvalidJson), integrity.Reasons.GetValueOrDefault(UnreadablePlanReason.MissingTracks),
            integrity.Reasons.GetValueOrDefault(UnreadablePlanReason.InvalidTrackId), integrity.Reasons.GetValueOrDefault(UnreadablePlanReason.MissingCountedVersion)),
        integrity.Complete ? [] : provisional, integrity.Complete ? [] : IncompleteCodes);

    // Never exposes plan content, exception text or other owners' data: only counts and the owner's own set ids.
    private static string[] Warnings(InsightIntegrity integrity) => integrity.Complete ? [] :
    [
        $"{integrity.UnreadableCountedVersionCount} counted saved-set plan(s) could not be read and were not counted.",
        "Results listed in integrity.provisionalResults are provisional: tracks in unreadable plans may be reported as never used or forgotten."
    ];
}
