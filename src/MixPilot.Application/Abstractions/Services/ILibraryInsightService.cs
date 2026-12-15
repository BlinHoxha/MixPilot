using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application.Abstractions.Services;

public interface ILibraryInsightService
{
    Task<LibraryInsightsSummaryResponse> Summary(LibraryInsightSummaryQuery query, CancellationToken ct);
    Task<LibraryInsightTracksResponse> Tracks(LibraryInsightTracksQuery query, CancellationToken ct);

    /// <summary>Validates and resolves a query against one calculation reference time. Invalid values raise a 400 <c>validation_failed</c>.</summary>
    InsightParameters Resolve(LibraryInsightQuery query);

    /// <summary>The shared usage model other features (for example rediscovery) reuse instead of recomputing the semantics.
    /// Check <see cref="LibraryUsage.IsAuthoritative"/> before treating classifications as authoritative.</summary>
    Task<LibraryUsage> GetUsage(InsightParameters parameters, CancellationToken ct);
}
