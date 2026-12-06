using Framework.Contracts.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;

namespace MixPilot.Api.Controllers;

[Authorize, ApiController, Route("api/v1/live")]
[ProducesResponseType<ProblemDetails>(401), ProducesResponseType<ValidationProblemDetails>(400)]
public sealed class LiveController(ILiveService live) : ControllerBase
{
    [HttpPost("next")]
    [ProducesResponseType<CommonResult<LiveNextResponse>>(200), ProducesResponseType<ProblemDetails>(404)]
    public async Task<ActionResult<CommonResult<LiveNextResponse>>> Next(LiveNextRequest request, CancellationToken ct) =>
        CommonResult<LiveNextResponse>.Success(await live.Next(request, ct));
}
