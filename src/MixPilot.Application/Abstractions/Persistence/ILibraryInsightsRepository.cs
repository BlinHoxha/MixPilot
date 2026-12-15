using MixPilot.Domain;

namespace MixPilot.Application.Abstractions.Persistence;

/// <summary>Owner-scoped reads for library insights. Set versions are only ever reached through the owner-filtered sets.</summary>
public interface ILibraryInsightsRepository
{
    Task<IReadOnlyList<InsightTrack>> GetTracks(CancellationToken ct);

    /// <summary>Saved sets in ascending id order, in keyset batches, each with only its counted version: the approved version
    /// when one is set, otherwise the latest. Historical versions that are not counted are never read.</summary>
    IAsyncEnumerable<CountedSet> StreamCountedSets(InsightScope scope, int batchSize, CancellationToken ct);

    /// <summary>Persisted musical activity of existing sets; both bounds are optional, <c>from</c> inclusive and <c>to</c> exclusive.</summary>
    Task<InsightActivity> CountActivity(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);
}
