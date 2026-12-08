using System.ComponentModel.DataAnnotations;
using Framework.Contracts.Pagination;
using Microsoft.Extensions.Logging;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application.Services;

public sealed class EnergyProfileService(IEnergyProfileRepository repository,
    ILogger<EnergyProfileService> logger, TimeProvider clock)
    : MixPilotService<EnergyProfile, IEnergyProfileRepository>(repository, logger, clock), IEnergyProfileService
{
    public async Task<PageResponse<EnergyProfileResponse>> Search(PageQuery query, CancellationToken ct)
    {
        var page = await EntityRepository.Search(query, ct);
        return PageResponse<EnergyProfileResponse>.Create(page.Items.Select(p => p.Response()), page.PageNumber, page.PageSize, page.TotalCount);
    }

    public async Task<EnergyProfileResponse> Get(Guid id, CancellationToken ct) =>
        (await EntityRepository.GetById(id, false, ct) ?? throw Missing()).Response();

    public async Task<EnergyProfileResponse> Create(SaveEnergyProfileRequest request, CancellationToken ct)
    {
        Validate(request);
        if (request.ExpectedRevision != 0)
            throw new RuleViolation("revision_conflict", "A new energy profile requires expectedRevision 0.", 409);
        await CheckName(request.Name, null, ct);
        var profile = New(request.Name, request.Points.Select(p => new EnergyPoint(p.At, p.Energy)).ToArray());
        await PersistNew(profile, ct);
        return profile.Response();
    }

    public async Task<EnergyProfileResponse> Update(Guid id, SaveEnergyProfileRequest request, CancellationToken ct)
    {
        var profile = await EntityRepository.GetById(id, true, ct) ?? throw Missing();
        Validate(request);
        CheckRevision(profile, request.ExpectedRevision);
        await CheckName(request.Name, id, ct);
        profile.Name = request.Name;
        profile.Points = request.Points.Select(p => new EnergyPoint(p.At, p.Energy)).ToArray();
        Touch(profile);
        await PersistChanges(ct);
        return profile.Response();
    }

    public async Task<EnergyProfileResponse> Duplicate(Guid id, DuplicateEnergyProfileRequest request, CancellationToken ct)
    {
        var source = await EntityRepository.GetById(id, false, ct) ?? throw Missing();
        Validate(request);
        await CheckName(request.Name, null, ct);
        var profile = New(request.Name, source.Points.ToArray());
        await PersistNew(profile, ct);
        return profile.Response();
    }

    public async Task Delete(Guid id, int revision, CancellationToken ct)
    {
        var profile = await EntityRepository.GetById(id, true, ct) ?? throw Missing();
        CheckRevision(profile, revision);
        await RemoveValidated(id, ct);
    }

    public async Task<SetRequirementsRequest> Resolve(SetRequirementsRequest request, CancellationToken ct)
    {
        if (request.EnergyProfileId is not { } id) return request;
        if (request.EnergyTargets is not null)
            throw new RuleViolation("validation_failed", "Supply either EnergyProfileId or EnergyTargets, not both.", 400);
        var profile = await EntityRepository.GetById(id, false, ct) ?? throw Missing();
        var requirements = request.WithEnergyPoints(profile.Points);
        return requirements;
    }

    private EnergyProfile New(string name, EnergyPoint[] points) => new()
    { Id = Guid.NewGuid(), Name = name, Points = points, CreatedAt = Clock.GetUtcNow(), UpdatedAt = Clock.GetUtcNow() };

    private async Task CheckName(string name, Guid? exceptId, CancellationToken ct)
    {
        if (await EntityRepository.NameExists(name.Trim().ToUpperInvariant(), exceptId, ct))
            throw new RuleViolation("energy_profile_name_conflict", "An energy profile with this name already exists.", 409);
    }

    private static void Validate(object request)
    {
        var errors = new List<ValidationResult>();
        if (!Validator.TryValidateObject(request, new ValidationContext(request), errors, true))
            throw new RuleViolation("validation_failed", string.Join(" ", errors.Select(e => e.ErrorMessage)), 400);
    }
}
