using System.ComponentModel.DataAnnotations;

namespace MixPilot.Contracts;

// Library insights (MP-INSIGHT-001). Everything is saved-set usage: appearing in a saved set is planned usage, not evidence
// that a track was played.

public enum LibraryInsightScope { Eligible, Approved }
public enum InsightTrackStatusFilter { All, NeverUsed, RecentlyImportedNeverUsed, OlderNeverUsed, Forgotten, Active, Used }
public enum InsightTrackSort { ImportedAt, AllTimeSavedSetCount, SelectedPeriodSavedSetCount, LastSavedSetAt, Artist, Title }
public enum InsightTrackStatus { NeverUsed, Forgotten, Active }
public enum InsightRankingBasis { AllTime, SelectedPeriod }

public class LibraryInsightQuery
{
    /// <summary>Inclusive lower bound of the selected period: ISO 8601 with Z or an explicit offset.</summary>
    [StringLength(40)] public string? From { get; init; }
    /// <summary>Exclusive upper bound of the selected period: ISO 8601 with Z or an explicit offset.</summary>
    [StringLength(40)] public string? To { get; init; }
    [EnumDataType(typeof(LibraryInsightScope))] public LibraryInsightScope Scope { get; init; } = LibraryInsightScope.Eligible;
    [Range(7, 730)] public int ForgottenDays { get; init; } = 90;
    [Range(1, 365)] public int RecentImportDays { get; init; } = 30;
}

public sealed class LibraryInsightSummaryQuery : LibraryInsightQuery
{
    [Range(1, 25)] public int Top { get; init; } = 5;
}

public sealed class LibraryInsightTracksQuery : LibraryInsightQuery
{
    [Range(1, 100000)] public int PageNumber { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
    [EnumDataType(typeof(InsightTrackStatusFilter))] public InsightTrackStatusFilter Status { get; init; } = InsightTrackStatusFilter.All;
    [EnumDataType(typeof(InsightTrackSort))] public InsightTrackSort? SortBy { get; init; }
    [EnumDataType(typeof(OrderDirection))] public OrderDirection? Direction { get; init; }
}

public sealed record InsightParametersResponse(int ForgottenDays, int RecentImportDays, int? Top);
public sealed record InsightPeriodResponse(bool IsSelected, DateTimeOffset? From, DateTimeOffset? To);

/// <summary>Machine-readable coverage. When <see cref="Complete"/> is false, counted saved-set plans were unreadable and every
/// result listed in <see cref="ProvisionalResults"/> is provisional: tracks in unreadable plans were not counted, so
/// never-used and forgotten results may be overstated. Consumers must not treat such a response as authoritative.</summary>
public sealed record InsightIntegrityResponse(bool Complete, int UnreadableCountedVersionCount, IReadOnlyList<Guid> UnreadableSetIds,
    bool UnreadableSetIdsTruncated, InsightUnreadableReasonsResponse UnreadableReasons,
    IReadOnlyList<string> ProvisionalResults, IReadOnlyList<string> WarningCodes);
public sealed record InsightUnreadableReasonsResponse(int InvalidJson, int MissingTracks, int InvalidTrackId, int MissingCountedVersion);

public sealed record InsightSetsResponse(int ExistingSetCount, int InScopeSetCount, int ReadableInScopeSetCount, int ApprovedSetCount,
    int? SelectedPeriodSetCount);
public sealed record InsightUsedFigures(int UsedTrackCount, double Utilization);
public sealed record InsightLibraryResponse(int TrackCount, InsightUsedFigures AllTime, InsightUsedFigures? SelectedPeriod);
public sealed record InsightClassificationResponse(int NeverUsedCount, int RecentlyImportedNeverUsedCount, int OlderNeverUsedCount,
    int ForgottenCount, int ActiveCount);
public sealed record InsightActivityCounts(int SetsCreated, int MusicalVersionsCreated, int SubsequentMusicalVersionsCreated,
    int FirstApprovalsRecorded);
public sealed record InsightActivityResponse(InsightActivityCounts AllTime, InsightActivityCounts? SelectedPeriod);
public sealed record InsightRankingResponse(InsightRankingBasis Basis, int MinimumSavedSets);

public sealed record InsightMostUsedTrack(Guid TrackId, string Artist, string Title, string Genre, string Subgenre,
    int AllTimeSavedSetCount, int? SelectedPeriodSavedSetCount, DateTimeOffset? LastSavedSetAt);
public sealed record InsightMetricSet(int Appearances, int DistinctSets, int DistinctTracks);
public sealed record InsightMetadataValue(string Value, InsightMetricSet AllTime, InsightMetricSet? SelectedPeriod);
public sealed record InsightUnspecified(InsightMetricSet AllTime, InsightMetricSet? SelectedPeriod);
public sealed record InsightMetadataRanking(IReadOnlyList<InsightMetadataValue> Items, InsightUnspecified Unspecified);

public sealed record LibraryInsightsSummaryResponse(DateTimeOffset AsOf, string Basis, LibraryInsightScope Scope,
    InsightParametersResponse Parameters, InsightPeriodResponse Period, InsightSetsResponse Sets, InsightLibraryResponse Library,
    InsightClassificationResponse Classification, int UnresolvedTrackReferenceCount, InsightActivityResponse Activity,
    InsightRankingResponse Ranking, IReadOnlyList<InsightMostUsedTrack> MostUsedTracks, InsightMetadataRanking TopArtists,
    InsightMetadataRanking TopGenres, InsightMetadataRanking TopSubgenres, InsightIntegrityResponse Integrity,
    IReadOnlyList<string> Warnings);

public sealed record InsightTrackResponse(Guid TrackId, string Artist, string Title, string Version, string Genre, string Subgenre,
    DateTimeOffset ImportedAt, InsightTrackStatus Status, bool RecentlyImported, int AllTimeSavedSetCount,
    int? SelectedPeriodSavedSetCount, DateTimeOffset? LastSavedSetAt);

public sealed record LibraryInsightTracksResponse(DateTimeOffset AsOf, string Basis, LibraryInsightScope Scope,
    InsightParametersResponse Parameters, InsightPeriodResponse Period, InsightIntegrityResponse Integrity,
    IReadOnlyList<string> Warnings, Framework.Contracts.Pagination.PageResponse<InsightTrackResponse> Tracks);
