using Framework.Contracts.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;

namespace MixPilot.Api.Controllers;

[Authorize, ApiController, Route("api/v1/insights/library")]
[ProducesResponseType<ProblemDetails>(401), ProducesResponseType<ValidationProblemDetails>(400)]
public sealed class InsightsController(ILibraryInsightService insights) : ControllerBase
{
    [HttpGet("summary")]
    [ProducesResponseType<CommonResult<LibraryInsightsSummaryResponse>>(200)]
    public async Task<ActionResult<CommonResult<LibraryInsightsSummaryResponse>>> Summary([FromQuery] LibraryInsightSummaryQuery query,
        CancellationToken ct) => CommonResult<LibraryInsightsSummaryResponse>.Success(await insights.Summary(query, ct));

    [HttpGet("tracks")]
    [ProducesResponseType<CommonResult<LibraryInsightTracksResponse>>(200)]
    public async Task<ActionResult<CommonResult<LibraryInsightTracksResponse>>> Tracks([FromQuery] LibraryInsightTracksQuery query,
        CancellationToken ct) => CommonResult<LibraryInsightTracksResponse>.Success(await insights.Tracks(query, ct));
}
