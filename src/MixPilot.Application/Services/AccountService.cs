using MixPilot.Application.Abstractions.Identity;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application.Services;

public static class AccountRules
{
    public const int MaxIssuerLength = 500, MaxSubjectLength = 255;

    // Only an active account may use the service. The codes are stable API contract values.
    public static void RequireActive(Account account)
    {
        switch (account.Status)
        {
            case AccountStatus.Active: return;
            case AccountStatus.Suspended: throw new RuleViolation("account_suspended", "This account is suspended.", 403);
            case AccountStatus.PendingDeletion: throw new RuleViolation("account_pending_deletion", "This account is scheduled for deletion.", 403);
            case AccountStatus.Deleted: throw new RuleViolation("account_deleted", "This account was deleted.", 403);
            default: throw new RuleViolation("account_unavailable", "This account is not available.", 403);
        }
    }

    public static AccountResponse Map(Account account)
    {
        var limits = PlanLimits.For(account.Plan);
        return new(account.Id, account.Status, account.Plan, account.EmailVerifiedAt is not null,
            new(limits.MaxTracks, limits.MaxSavedSets, limits.MaxQueuedJobs, Enforced: false), account.CreatedAt);
    }
}

public sealed class AccountService(IAccountStore store, ICurrentUser user, TimeProvider clock) : IAccountService
{
    public async Task<BootstrapResult> Bootstrap(IdentityEvidence evidence, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(evidence.Issuer) || string.IsNullOrWhiteSpace(evidence.Subject))
            throw new RuleViolation("authentication_required", "An authenticated subject and issuer are required.", 401);
        if (evidence.Issuer.Length > AccountRules.MaxIssuerLength || evidence.Subject.Length > AccountRules.MaxSubjectLength)
            throw new RuleViolation("identity_invalid", "The identity provider's issuer or subject is too long.", 403);
        var existing = await store.FindByIdentity(evidence.Issuer, evidence.Subject, ct);
        if (existing is not null)
        {
            AccountRules.RequireActive(existing);
            return new(AccountRules.Map(existing), false);
        }
        if (!evidence.EmailVerified)
            throw new RuleViolation("email_not_verified", "A verified email address is required to create an account.", 403);
        var now = clock.GetUtcNow();
        var created = await store.Create(evidence.Issuer, evidence.Subject, AccountKeys.NewOwnerKey(), now, now, ct);
        AccountRules.RequireActive(created.Account);
        return new(AccountRules.Map(created.Account), created.Created);
    }

    public async Task<AccountResponse> Current(CancellationToken ct)
    {
        var account = await store.FindByOwnerKey(user.OwnerKey, ct)
            ?? throw new RuleViolation("account_not_bootstrapped", "Create your account with POST /api/v1/me first.", 403);
        AccountRules.RequireActive(account);
        return AccountRules.Map(account);
    }
}
