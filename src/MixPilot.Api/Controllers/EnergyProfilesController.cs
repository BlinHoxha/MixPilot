using System.ComponentModel.DataAnnotations;
using Framework.Contracts.Common;
using Framework.Contracts.Pagination;
using Microsoft.AspNetCore.Mvc;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;

namespace MixPilot.Api.Controllers;

[ApiController, Route("api/v1/energy-profiles")]
public sealed class EnergyProfilesController(IEnergyProfileService profiles) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<CommonResult<PageResponse<EnergyProfileResponse>>>> Search([FromQuery] PageQuery query, CancellationToken ct) =>
        CommonResult<PageResponse<EnergyProfileResponse>>.Success(await profiles.Search(query, ct));
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<CommonResult<EnergyProfileResponse>>> Get(Guid id, CancellationToken ct) =>
        CommonResult<EnergyProfileResponse>.Success(await profiles.Get(id, ct));
    [HttpPost, Idempotent]
    [ProducesResponseType<CommonResult<EnergyProfileResponse>>(201)]
    public async Task<ActionResult<CommonResult<EnergyProfileResponse>>> Create(SaveEnergyProfileRequest request, CancellationToken ct)
    {
        var profile = await profiles.Create(request, ct);
        return CreatedAtAction(nameof(Get), new { id = profile.Id }, CommonResult<EnergyProfileResponse>.Success(profile));
    }
    [HttpPut("{id:guid}")]
    public async Task<ActionResult<CommonResult<EnergyProfileResponse>>> Update(Guid id, SaveEnergyProfileRequest request, CancellationToken ct) =>
        CommonResult<EnergyProfileResponse>.Success(await profiles.Update(id, request, ct));
    [HttpPost("{id:guid}/duplicate"), Idempotent]
    [ProducesResponseType<CommonResult<EnergyProfileResponse>>(201)]
    public async Task<ActionResult<CommonResult<EnergyProfileResponse>>> Duplicate(Guid id, DuplicateEnergyProfileRequest request, CancellationToken ct)
    {
        var profile = await profiles.Duplicate(id, request, ct);
        return CreatedAtAction(nameof(Get), new { id = profile.Id }, CommonResult<EnergyProfileResponse>.Success(profile));
    }
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, int.MaxValue)] int expectedRevision, CancellationToken ct)
    { await profiles.Delete(id, expectedRevision, ct); return NoContent(); }
}
