using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Domain;

namespace MixPilot.Infrastructure.Persistence.Repositories;

/// <summary>Owner-scoped reads. Set versions are reached only through <c>context.Sets</c>, which carries the owner filter;
/// <c>SetVersion</c> is not an owned entity and is never queried directly.</summary>
public sealed class LibraryInsightsRepository(MixPilotDbContext context) : ILibraryInsightsRepository
{
    public async Task<IReadOnlyList<InsightTrack>> GetTracks(CancellationToken ct) =>
        (await context.Tracks.AsNoTracking().OrderBy(t => t.Id)
            .Select(t => new { t.Id, t.Artist, t.Title, t.Version, t.Genre, t.Subgenre, t.CreatedAt })
            .ToListAsync(ct))
        .Select(t => new InsightTrack(t.Id, t.Artist, t.Title, t.Version, t.Genre, t.Subgenre, t.CreatedAt)).ToArray();

    public async IAsyncEnumerable<CountedSet> StreamCountedSets(InsightScope scope, int batchSize,
        [EnumeratorCancellation] CancellationToken ct)
    {
        bool approvedOnly = scope == InsightScope.Approved;
        Guid after = Guid.Empty;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // One statement per batch. Scalar subqueries through each set's own Versions navigation read the counted version (the
            // approved one when set, otherwise the highest number) by its primary key, so no other version's plan text is read, a set
            // whose counted version is missing is still returned, and SetVersion is only ever reached through the owner-filtered sets.
            var batch = await context.Sets.AsNoTracking()
                .Where(s => s.Id.CompareTo(after) > 0 && (!approvedOnly || s.ApprovedVersion != null))
                .OrderBy(s => s.Id).Take(batchSize)
                .Select(s => new
                {
                    s.Id,
                    s.ApprovedVersion,
                    Created = s.Versions.Where(v => v.Number == (s.ApprovedVersion ?? s.Versions.Max(x => x.Number)))
                        .Select(v => (DateTimeOffset?)v.CreatedAt).FirstOrDefault(),
                    Plan = s.Versions.Where(v => v.Number == (s.ApprovedVersion ?? s.Versions.Max(x => x.Number)))
                        .Select(v => v.PlanJson).FirstOrDefault(),
                    Number = (int?)(s.ApprovedVersion ?? s.Versions.Max(x => x.Number)),
                })
                .ToListAsync(ct);
            foreach (var row in batch)
                yield return row.Created is null
                    ? new(row.Id, row.ApprovedVersion, null, null, null)
                    : new(row.Id, row.ApprovedVersion, row.Number, row.Created, row.Plan);
            if (batch.Count < batchSize) yield break;
            after = batch[^1].Id;
        }
    }

    public async Task<InsightActivity> CountActivity(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var sets = context.Sets.AsNoTracking().AsQueryable();
        if (from is { } f1) sets = sets.Where(s => s.CreatedAt >= f1);
        if (to is { } t1) sets = sets.Where(s => s.CreatedAt < t1);
        var created = context.Sets.AsNoTracking().SelectMany(s => s.Versions);
        if (from is { } f2) created = created.Where(v => v.CreatedAt >= f2);
        if (to is { } t2) created = created.Where(v => v.CreatedAt < t2);
        var approved = context.Sets.AsNoTracking().SelectMany(s => s.Versions).Where(v => v.ApprovedAt != null);
        if (from is { } f3) approved = approved.Where(v => v.ApprovedAt >= f3);
        if (to is { } t3) approved = approved.Where(v => v.ApprovedAt < t3);
        return new(await sets.CountAsync(ct), await created.CountAsync(ct), await created.CountAsync(v => v.Number > 1, ct),
            await approved.CountAsync(ct));
    }
}
