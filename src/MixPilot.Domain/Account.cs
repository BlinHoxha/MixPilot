using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Framework.Domain.Abstractions;

namespace MixPilot.Domain;

public static class AccountStatus
{
    public const string Active = "active", Suspended = "suspended", PendingDeletion = "pendingDeletion", Deleted = "deleted";
}

public static class AccountPlan
{
    public const string Free = "free", Pro = "pro";
}

// Static, provisional plan limits (MP-ACCT-001 foundation). They are reported by GET /api/v1/me and are NOT enforced yet: the values and
// the enforcement belong to a separate quota task.
public sealed record PlanLimits(int MaxTracks, int MaxSavedSets, int MaxQueuedJobs)
{
    public static PlanLimits For(string plan) => plan == AccountPlan.Pro ? new(5000, 500, 10) : new(2000, 25, 3);
}

// The data owner. OwnerKey is opaque and independent of the identity provider's claims; (Issuer, Subject) only maps a login to it.
public sealed class Account : BaseEntity<Guid>
{
    public string OwnerKey { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Status { get; set; } = AccountStatus.Active;
    public string Plan { get; set; } = AccountPlan.Free;
    public DateTimeOffset? EmailVerifiedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class AccountKeys
{
    public static string NewOwnerKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static bool IsOwnerKey(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    // The pre-account derivation. Used only for the Development identity and the test identity so that existing local data and
    // fixtures stay attached to their account. Hosted accounts always receive NewOwnerKey().
    public static string LegacyOwnerKey(string issuer, string subject) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { issuer, subject }))));
}
