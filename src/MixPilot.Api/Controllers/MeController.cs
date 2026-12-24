using System.Security.Claims;
using Framework.Contracts.Common;
using Microsoft.AspNetCore.Mvc;
using MixPilot.Application.Abstractions.Identity;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;

namespace MixPilot.Api.Controllers;

[ApiController, Route("api/v1/me")]
public sealed class MeController(IAccountService accounts) : ControllerBase
{
    // Account bootstrap: idempotent, safe to call concurrently, and the only authenticated endpoint usable without an account.
    [HttpPost, AllowWithoutAccount]
    [ProducesResponseType<CommonResult<AccountResponse>>(201), ProducesResponseType<CommonResult<AccountResponse>>(200)]
    public async Task<ActionResult<CommonResult<AccountResponse>>> Bootstrap(CancellationToken ct)
    {
        bool verified = HasVerifiedEmail(User);
        var result = await accounts.Bootstrap(new IdentityEvidence(User.FindFirstValue("iss"), User.FindFirstValue("sub"), verified), ct);
        if (result.Created) Response.Headers.Location = "/api/v1/me";
        return StatusCode(result.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK, CommonResult<AccountResponse>.Success(result.Account));
    }

    // Verified-email evidence comes only from the validated token's claims (or the Development/test identity), never from the request.
    // Accepted: exactly ONE non-blank "email" claim and exactly ONE "email_verified" claim whose value is exactly "true" in any letter case
    // (a JSON boolean true arrives as such a value; some providers send the string). No trimming and no other spelling is accepted.
    // Missing, false, empty, padded (" true "), "1", "yes", duplicate or array-valued (several claims) evidence is rejected as ambiguous.
    private static bool HasVerifiedEmail(ClaimsPrincipal user)
    {
        var emails = user.FindAll("email").ToArray();
        var flags = user.FindAll("email_verified").ToArray();
        return emails.Length == 1 && !string.IsNullOrWhiteSpace(emails[0].Value)
            && flags.Length == 1 && string.Equals(flags[0].Value, "true", StringComparison.OrdinalIgnoreCase);
    }

    [HttpGet]
    [ProducesResponseType<CommonResult<AccountResponse>>(200)]
    public async Task<ActionResult<CommonResult<AccountResponse>>> Get(CancellationToken ct) =>
        CommonResult<AccountResponse>.Success(await accounts.Current(ct));
}
