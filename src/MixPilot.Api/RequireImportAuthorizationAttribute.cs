using Microsoft.AspNetCore.Mvc.Filters;
using MixPilot.Domain;

namespace MixPilot.Api;

/// <summary>Checks the declaration before a keyed request can replay a previous import.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireImportAuthorizationAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (!bool.TryParse(context.HttpContext.Request.Query["authorizationConfirmed"], out var confirmed) || !confirmed)
            throw new RuleViolation("authorization_required", "Import requires an authorization declaration.");
    }
}
