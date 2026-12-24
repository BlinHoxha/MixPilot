using Microsoft.EntityFrameworkCore;
using MixPilot.Application.Abstractions.Identity;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Domain;

namespace MixPilot.Infrastructure.Persistence.Repositories;

// Accounts live in the same database and migration history but are read through their own short-lived context: the owner-filtered
// request context needs an owner key, which is exactly what this store looks up. The context created here never reads owned data.
public sealed class AccountStore(DbContextOptions<MixPilotDbContext> options) : IAccountStore
{
    private sealed class NoOwner : ICurrentUser
    {
        public string OwnerKey => throw new InvalidOperationException("The account store does not read owner-scoped data.");
    }

    private MixPilotDbContext Open() => new(options, new NoOwner());

    public async Task<Account?> FindByIdentity(string issuer, string subject, CancellationToken ct)
    {
        await using var db = Open();
        return await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Issuer == issuer && a.Subject == subject, ct);
    }

    public async Task<Account?> FindByOwnerKey(string ownerKey, CancellationToken ct)
    {
        await using var db = Open();
        return await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.OwnerKey == ownerKey, ct);
    }

    public async Task<AccountCreation> Create(string issuer, string subject, string ownerKey, DateTimeOffset? emailVerifiedAt,
        DateTimeOffset now, CancellationToken ct)
    {
        var account = new Account
        {
            Id = Guid.NewGuid(), OwnerKey = ownerKey, Issuer = issuer, Subject = subject, Status = AccountStatus.Active,
            Plan = AccountPlan.Free, EmailVerifiedAt = emailVerifiedAt, CreatedAt = now, UpdatedAt = now
        };
        try
        {
            await using var db = Open();
            db.Accounts.Add(account);
            await db.SaveChangesAsync(ct);
            return new(account, true);
        }
        catch (DbUpdateException)
        {
            // The unique indexes on (Issuer, Subject) and OwnerKey decide a race. If the identity now exists, another request won it;
            // otherwise (an owner-key collision or a different failure) the original error is not hidden.
            var winner = await FindByIdentity(issuer, subject, ct);
            if (winner is null) throw;
            return new(winner, false);
        }
    }
}
