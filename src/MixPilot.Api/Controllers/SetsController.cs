using System.ComponentModel.DataAnnotations;
using Framework.Contracts.Common;
using Framework.Contracts.Pagination;
using Microsoft.AspNetCore.Mvc;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;

namespace MixPilot.Api.Controllers;

[ApiController, Route("api/v1/sets")]
[ProducesResponseType<ProblemDetails>(422), ProducesResponseType<ProblemDetails>(409)]
public sealed class SetsController(ISetService sets) : ControllerBase
{
    [HttpPost("journeys")]
    [ProducesResponseType<CommonResult<SetJourneysResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetJourneysResponse>>> Journeys(SetRequirementsRequest request, CancellationToken ct) =>
        CommonResult<SetJourneysResponse>.Success(await sets.Journeys(request, ct));
    [HttpPost("eligibility")]
    [ProducesResponseType<CommonResult<SetEligibilityResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetEligibilityResponse>>> Eligibility(SetRequirementsRequest request, CancellationToken ct) =>
        CommonResult<SetEligibilityResponse>.Success(await sets.Eligibility(request, ct));
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(204), ProducesResponseType<ProblemDetails>(404)]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, int.MaxValue)] int expectedRevision, CancellationToken ct)
    { await sets.Delete(id, expectedRevision, ct); return NoContent(); }
    [HttpGet]
    [ProducesResponseType<CommonResult<PageResponse<SetSummaryResponse>>>(200)]
    public async Task<ActionResult<CommonResult<PageResponse<SetSummaryResponse>>>> Search([FromQuery] PageQuery query, CancellationToken ct) =>
        CommonResult<PageResponse<SetSummaryResponse>>.Success(await sets.Search(query, ct));
    [HttpGet("{id:guid}")]
    [ProducesResponseType<CommonResult<SetResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetResponse>>> Get(Guid id, CancellationToken ct) =>
        CommonResult<SetResponse>.Success(await sets.Get(id, null, ct));
    [HttpGet("{id:guid}/health")]
    [ProducesResponseType<CommonResult<SetHealthResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetHealthResponse>>> Health(Guid id,
        CancellationToken ct, [FromQuery, Range(1, int.MaxValue)] int? version = null) =>
        CommonResult<SetHealthResponse>.Success(await sets.Health(id, version, ct));
    [HttpGet("{id:guid}/export")]
    [ProducesResponseType<CommonResult<SetExportResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetExportResponse>>> Export(Guid id,
        [FromQuery, Required, RegularExpression("^(m3u8|rekordbox)$")] string format,
        CancellationToken ct, [FromQuery, Range(1, int.MaxValue)] int? version = null) =>
        CommonResult<SetExportResponse>.Success(await sets.Export(id,
            Enum.Parse<SetExportFormat>(format, ignoreCase: true), version, ct));
    [HttpGet("{id:guid}/positions/{position:int:min(1)}/alternatives")]
    [ProducesResponseType<CommonResult<SetAlternativesResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetAlternativesResponse>>> Alternatives(Guid id, int position,
        CancellationToken ct, [FromQuery, Range(1, 25)] int limit = 10) =>
        CommonResult<SetAlternativesResponse>.Success(await sets.Alternatives(id, position, limit, ct));
    [HttpGet("{id:guid}/versions")]
    [ProducesResponseType<CommonResult<IReadOnlyList<SetVersionResponse>>>(200)]
    public async Task<ActionResult<CommonResult<IReadOnlyList<SetVersionResponse>>>> Versions(Guid id, CancellationToken ct) =>
        CommonResult<IReadOnlyList<SetVersionResponse>>.Success(await sets.Versions(id, ct));
    [HttpGet("{id:guid}/versions/{version:int:min(1)}")]
    [ProducesResponseType<CommonResult<SetResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetResponse>>> Version(Guid id, int version, CancellationToken ct) =>
        CommonResult<SetResponse>.Success(await sets.Get(id, version, ct));
    [HttpPost("{id:guid}/versions/{version:int:min(1)}/approve")]
    [ProducesResponseType<CommonResult<SetResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetResponse>>> Approve(Guid id, int version, ApproveSetVersionRequest request, CancellationToken ct) =>
        CommonResult<SetResponse>.Success(await sets.Approve(id, version, request, ct));
    [HttpPost("generate")]
    [Idempotent]
    [ProducesResponseType<CommonResult<SetResponse>>(201)]
    public async Task<ActionResult<CommonResult<SetResponse>>> Generate(GenerateSetRequest request, CancellationToken ct)
    {
        var set = await sets.Generate(request, ct);
        return CreatedAtAction(nameof(Get), new { id = set.Id }, CommonResult<SetResponse>.Success(set));
    }
    [HttpPost("{id:guid}/regenerate")]
    [ProducesResponseType<CommonResult<SetResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetResponse>>> Regenerate(Guid id, RegenerateSetRequest request, CancellationToken ct) =>
        CommonResult<SetResponse>.Success(await sets.Regenerate(id, request, ct));
    [HttpPut("{id:guid}/tracks")]
    [ProducesResponseType<CommonResult<SetResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetResponse>>> Edit(Guid id, EditSetRequest request, CancellationToken ct) =>
        CommonResult<SetResponse>.Success(await sets.Edit(id, request, ct));
    [HttpPut("{id:guid}/name")]
    [ProducesResponseType<CommonResult<SetResponse>>(200)]
    public async Task<ActionResult<CommonResult<SetResponse>>> Rename(Guid id, RenameSetRequest request, CancellationToken ct) =>
        CommonResult<SetResponse>.Success(await sets.Rename(id, request, ct));
}


