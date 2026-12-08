using Framework.Contracts.Pagination;
using MixPilot.Contracts;

namespace MixPilot.Application.Abstractions.Services;

public interface IEnergyProfileService
{
    Task<PageResponse<EnergyProfileResponse>> Search(PageQuery query, CancellationToken ct);
    Task<EnergyProfileResponse> Get(Guid id, CancellationToken ct);
    Task<EnergyProfileResponse> Create(SaveEnergyProfileRequest request, CancellationToken ct);
    Task<EnergyProfileResponse> Update(Guid id, SaveEnergyProfileRequest request, CancellationToken ct);
    Task<EnergyProfileResponse> Duplicate(Guid id, DuplicateEnergyProfileRequest request, CancellationToken ct);
    Task Delete(Guid id, int revision, CancellationToken ct);
    Task<SetRequirementsRequest> Resolve(SetRequirementsRequest request, CancellationToken ct);
}
