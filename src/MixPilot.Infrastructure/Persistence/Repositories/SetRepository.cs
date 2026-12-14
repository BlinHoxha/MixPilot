using Framework.Contracts.Pagination;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Infrastructure.Persistence.Repositories;

public sealed class SetRepository : MixPilotRepository<DjSet>, ISetRepository
{
    private readonly MixPilotDbContext context;

    public SetRepository(MixPilotDbContext context, ILogger<SetRepository> logger) : base(context, logger)
    {
        this.context = context;
    }

    public override IQueryable<DjSet> Query(bool track = false) => base.Query(track).Include(s => s.Versions);
    public async Task<IReadOnlyList<string>> Names(CancellationToken ct) =>
        await base.Query().Select(s => s.Name).ToArrayAsync(ct);
    public async Task DeleteWithJobLinks(DjSet set, CancellationToken ct)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        // Both queries retain the context's owner filter. A concurrent revision change rolls
        // the job-link update back along with the failed delete.
        await context.SetGenerationJobs.Where(j => j.ResultSetId == set.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(j => j.ResultSetId, (Guid?)null), ct);
        context.Sets.Remove(set);
        await SaveChanges(ct);
        await transaction.CommitAsync(ct);
    }
    public Task<PageResponse<DjSet>> Search(PageQuery query, CancellationToken ct) => Page(base.Query(), query, ct);
}

