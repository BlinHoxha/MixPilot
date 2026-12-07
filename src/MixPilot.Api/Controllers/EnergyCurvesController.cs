using Framework.Contracts.Common;
using Microsoft.AspNetCore.Mvc;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Api.Controllers;

[ApiController, Route("api/v1/energy-curves")]
public sealed class EnergyCurvesController : ControllerBase
{
    [HttpGet("presets")]
    [ProducesResponseType<CommonResult<IReadOnlyList<EnergyCurvePresetResponse>>>(200)]
    public ActionResult<CommonResult<IReadOnlyList<EnergyCurvePresetResponse>>> Presets() =>
        CommonResult<IReadOnlyList<EnergyCurvePresetResponse>>.Success(EnergyCurvePresets.All()
            .Select(p => new EnergyCurvePresetResponse((EnergyCurveType)p.Curve, p.Label, p.Exact,
                p.Points.Select(point => new EnergyPointRequest(point.At, point.Energy)).ToArray())).ToArray());
}
