using Framework.Contracts.Pagination;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application.Abstractions.Persistence;

public interface IEnergyProfileRepository : IOwnedRepository<EnergyProfile>
{
    Task<PageResponse<EnergyProfile>> Search(PageQuery query, CancellationToken ct);
    Task<bool> NameExists(string normalizedName, Guid? exceptId, CancellationToken ct);
}
