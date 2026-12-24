using MixPilot.Domain;

namespace MixPilot.Application.Abstractions.Persistence;

public readonly record struct AccountCreation(Account Account, bool Created);

// Reads and writes accounts outside the owner-filtered data context: an account is looked up before an owner key exists.
public interface IAccountStore
{
    Task<Account?> FindByIdentity(string issuer, string subject, CancellationToken ct);
    Task<Account?> FindByOwnerKey(string ownerKey, CancellationToken ct);
    // Race-safe: when another request created the same (issuer, subject) first, that account is returned with Created = false.
    Task<AccountCreation> Create(string issuer, string subject, string ownerKey, DateTimeOffset? emailVerifiedAt, DateTimeOffset now, CancellationToken ct);
}
