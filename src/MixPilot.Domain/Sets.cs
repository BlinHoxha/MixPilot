using System.Text.Json.Serialization;

namespace MixPilot.Domain;

public sealed record GenerationOptions
{
    public Guid? ForbiddenOpeningTrackId { get; init; }
    public IReadOnlySet<Guid> PenalizedTrackIds { get; init; } = new HashSet<Guid>();
    public const double Penalty = 0.15;
    /// <summary>Tracks to prefer when they are nearly as good as the best candidate. Empty for ordinary generation.</summary>
    public IReadOnlySet<Guid> Preferred { get; init; } = new HashSet<Guid>();
}

public sealed record SetJourney(string Variant, SetPlan Plan);

public sealed record SetRequirements(int DurationSeconds, decimal MinBpm, decimal MaxBpm,
    string? Genre, string? Mood, bool? HasVocals, EnergyCurve EnergyCurve, SetMode Mode,
    string Territory, Guid[] ExcludedTrackIds)
{
    public EnergyPoint[]? EnergyTargets { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RediscoveryPreference? Rediscovery { get; init; }
}

public sealed record EnergyPoint(double At, double Energy);

public sealed record PlannedTrack(int Position, TrackSnapshot Track, bool IsLocked,
    double Compatibility, string[] Reasons)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RediscoveryCategory? Rediscovery { get; init; }
}

public sealed record RankedAlternative(TrackSnapshot Track, double Score, double Transition,
    double EnergyFit, double DurationFit, IReadOnlyList<string> Reasons);

public sealed record SetEligibility(int LibraryCount, IReadOnlyList<EligibilityStep> Steps,
    int EligibleCount, string? BlockingFilter);
public sealed record EligibilityStep(string Filter, string Description, int RemainingCount);

public sealed record SetPlan(SetRequirements Requirements, PlannedTrack[] Tracks, string[] Warnings)
{
    public VersionOrigin? Origin { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RediscoveryOutcome? Rediscovery { get; init; }
    public int DurationSeconds => Tracks.Sum(t => t.Track.DurationSeconds);
}

public sealed record VersionOrigin(string Kind, string? Variant = null, int? Position = null,
    int? PredictedHealth = null, int? ActualHealth = null);

public sealed class DjSet : OwnedEntity
{
    public string Name { get; set; } = "";
    public int? ApprovedVersion { get; set; }
    public List<SetVersion> Versions { get; set; } = [];
}

public sealed class SetVersion
{
    public Guid SetId { get; set; }
    public int Number { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ApprovedAt { get; set; }
    public string PlanJson { get; set; } = "";
}

public sealed class RuleViolation(string code, string message, int statusCode = 422) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}
