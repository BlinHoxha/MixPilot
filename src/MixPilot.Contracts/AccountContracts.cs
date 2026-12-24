namespace MixPilot.Contracts;

public sealed record PlanLimitsResponse(int MaxTracks, int MaxSavedSets, int MaxQueuedJobs, bool Enforced);

// OwnerKey is internal and never returned.
public sealed record AccountResponse(Guid AccountId, string Status, string Plan, bool EmailVerified,
    PlanLimitsResponse Limits, DateTimeOffset CreatedAt);
