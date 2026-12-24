using MixPilot.Application.Abstractions.Identity;
using MixPilot.Contracts;

namespace MixPilot.Application.Abstractions.Services;

public readonly record struct BootstrapResult(AccountResponse Account, bool Created);

public interface IAccountService
{
    // Idempotent: creates the caller's account once (verified email required) and returns it on every later call.
    Task<BootstrapResult> Bootstrap(IdentityEvidence evidence, CancellationToken ct);
    Task<AccountResponse> Current(CancellationToken ct);
}
