using Framework.Contracts.Pagination;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Contracts;
using MixPilot.Domain;
using Npgsql;

namespace MixPilot.Infrastructure.Persistence.Repositories;

public sealed class EnergyProfileRepository(MixPilotDbContext context, ILogger<EnergyProfileRepository> logger)
    : MixPilotRepository<EnergyProfile>(context, logger), IEnergyProfileRepository
{
    public Task<PageResponse<EnergyProfile>> Search(PageQuery query, CancellationToken ct) => Page(Query(), query, ct);
    public Task<bool> NameExists(string normalizedName, Guid? exceptId, CancellationToken ct) =>
        Query().AnyAsync(p => p.NormalizedName == normalizedName && (!exceptId.HasValue || p.Id != exceptId.Value), ct);

    protected override RuleViolation UniqueConflict(PostgresException error) =>
        error.ConstraintName == "IX_EnergyProfiles_OwnerKey_NormalizedName"
            ? new("energy_profile_name_conflict", "An energy profile with this name already exists.", 409)
            : base.UniqueConflict(error);
}
