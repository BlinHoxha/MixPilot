using System.ComponentModel.DataAnnotations;
using Framework.Contracts.Common;
using Framework.Contracts.Pagination;
using Microsoft.AspNetCore.Mvc;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;

namespace MixPilot.Api.Controllers;

[ApiController, Route("api/v1/imports")]
public sealed class ImportsController(ITrackService library) : ControllerBase
{
    [HttpPost("csv")]
    [Idempotent]
    [ProducesResponseType<ValidationProblemDetails>(400)]
    [ProducesResponseType<CommonResult<ImportResponse>>(200)]
    public async Task<ActionResult<CommonResult<ImportResponse>>> Import(CsvImportRequest request, CancellationToken ct) =>
        CommonResult<ImportResponse>.Success(await library.Import(request, ct));

    [HttpPost("rekordbox")]
    [Consumes("application/xml", "text/xml")]
    [RequestSizeLimit(16 * 1024 * 1024)]
    [RequireImportAuthorization]
    [Idempotent]
    [ProducesResponseType<CommonResult<RekordboxImportResponse>>(200)]
    public async Task<ActionResult<CommonResult<RekordboxImportResponse>>> ImportRekordbox(
        [FromQuery] bool authorizationConfirmed, CancellationToken ct) =>
        CommonResult<RekordboxImportResponse>.Success(await library.ImportRekordbox(Request.Body, authorizationConfirmed, ct));
}

