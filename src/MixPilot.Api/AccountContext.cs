using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Services;
using MixPilot.Domain;

namespace MixPilot.Api;

// Marks the few authenticated endpoints that may be called before the caller has an account (POST /api/v1/me).
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class AllowWithoutAccountAttribute : Attribute;

// The account resolved for the current request. HttpCurrentUser reads the owner key from here; nothing derives it from claims.
public sealed class AccountContext
{
    public Guid? AccountId { get; private set; }
    public string? OwnerKey { get; private set; }
    public void Set(Account account) { AccountId = account.Id; OwnerKey = account.OwnerKey; }
}

// Development identity and tests only: ensures the account exists so existing local flows and fixtures need no bootstrap call.
public interface IAccountProvisioner
{
    Task Ensure(ClaimsPrincipal user, HttpRequest request, CancellationToken ct);
}

public sealed class DevelopmentAccountProvisioner(IAccountStore store, TimeProvider clock) : IAccountProvisioner
{
    public async Task Ensure(ClaimsPrincipal user, HttpRequest request, CancellationToken ct)
    {
        string? issuer = user.FindFirstValue("iss"), subject = user.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject)) return;
        if (await store.FindByIdentity(issuer, subject, ct) is not null) return;
        var now = clock.GetUtcNow();
        await store.Create(issuer, subject, AccountKeys.LegacyOwnerKey(issuer, subject), now, now, ct);
    }
}

public sealed class AccountMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, AccountContext account, IAccountStore store)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint is not null && context.User.Identity?.IsAuthenticated == true &&
            endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null)
        {
            if (context.RequestServices.GetService<IAccountProvisioner>() is { } provisioner)
                await provisioner.Ensure(context.User, context.Request, context.RequestAborted);
            if (endpoint.Metadata.GetMetadata<AllowWithoutAccountAttribute>() is null)
            {
                string? issuer = context.User.FindFirstValue("iss"), subject = context.User.FindFirstValue("sub");
                if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject))
                    throw new RuleViolation("authentication_required", "An authenticated subject and issuer are required.", 401);
                var found = await store.FindByIdentity(issuer, subject, context.RequestAborted)
                    ?? throw new RuleViolation("account_not_bootstrapped", "Create your account with POST /api/v1/me first.", 403);
                AccountRules.RequireActive(found);
                account.Set(found);
            }
        }
        await next(context);
    }
}
