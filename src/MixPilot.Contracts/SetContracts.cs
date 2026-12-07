using System.ComponentModel.DataAnnotations;

namespace MixPilot.Contracts;

public sealed record EnergyPointRequest(double At, double Energy);
public sealed record EnergyCurvePresetResponse(EnergyCurveType Curve, string Label, bool Exact,
    IReadOnlyList<EnergyPointRequest> Points);

public sealed class SetRequirementsRequest : IValidatableObject
{
    [Range(60, 28800)] public int DurationSeconds { get; init; } = 3600;
    [Range(typeof(decimal), "20", "300", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)] public decimal MinBpm { get; init; } = 110;
    [Range(typeof(decimal), "20", "300", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)] public decimal MaxBpm { get; init; } = 140;
    [StringLength(100)] public string? Genre { get; init; }
    [StringLength(100)] public string? Mood { get; init; }
    public bool? HasVocals { get; init; }
    [EnumDataType(typeof(EnergyCurveType))] public EnergyCurveType EnergyCurve { get; init; } = EnergyCurveType.GradualBuild;
    public EnergyPointRequest[]? EnergyTargets { get; init; }
    [EnumDataType(typeof(PlanningMode))] public PlanningMode Mode { get; init; } = PlanningMode.Planning;
    [Required, RegularExpression("^[A-Z]{2}$")] public string Territory { get; init; } = "HU";
    [Required, MaxLength(1000)] public Guid[] ExcludedTrackIds { get; init; } = [];
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (MinBpm > MaxBpm) yield return new("MinBpm cannot exceed MaxBpm.", [nameof(MinBpm)]);
        if (EnergyTargets is not { } points) yield break;
        if (points.Length is < 2 or > 12)
        {
            yield return new("EnergyTargets must contain 2 to 12 points.", [nameof(EnergyTargets)]);
            yield break;
        }
        for (int i = 0; i < points.Length; i++)
        {
            var point = points[i];
            if (point is null || !double.IsFinite(point.At) || !double.IsFinite(point.Energy) ||
                point.At is < 0 or > 1 || point.Energy is < 1 or > 10 ||
                point.At != Math.Round(point.At, 2) || point.Energy != Math.Round(point.Energy, 2) ||
                (i == 0 && point.At != 0) || (i == points.Length - 1 && point.At != 1) ||
                (i > 0 && (points[i - 1] is null || point.At <= points[i - 1].At)))
                yield return new("EnergyTargets must have increasing positions from 0 to 1 and energy from 1 to 10, with at most 2 decimals.", [nameof(EnergyTargets)]);
        }
    }
}

public sealed class GenerateSetRequest : IValidatableObject
{
    [Required, StringLength(150)] public string Name { get; init; } = "";
    [Required] public SetRequirementsRequest Requirements { get; init; } = new();
    public string? Variant { get; init; }
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (Variant is not (null or "best" or "opening" or "path"))
            yield return new("Variant must be best, opening or path.", [nameof(Variant)]);
    }
}

public sealed class RegenerateSetRequest
{
    [Range(1, int.MaxValue)] public int ExpectedRevision { get; init; }
    [Required] public SetRequirementsRequest Requirements { get; init; } = new();
}

public sealed class EditSetRequest
{
    [Range(1, int.MaxValue)] public int ExpectedRevision { get; init; }
    [Required, MinLength(1), MaxLength(200)] public Guid[] OrderedTrackIds { get; init; } = [];
    [Required, MaxLength(200)] public Guid[] LockedTrackIds { get; init; } = [];
    public EditSetOriginRequest? Origin { get; init; }
}

public sealed class EditSetOriginRequest
{
    public string Kind { get; init; } = "";
    public int? Position { get; init; }
    public int? PredictedHealth { get; init; }
}

public sealed record VersionOriginResponse(string Kind, string? Variant = null, int? Position = null,
    int? PredictedHealth = null, int? ActualHealth = null);

public sealed class ApproveSetVersionRequest
{
    [Range(1, int.MaxValue)] public int ExpectedRevision { get; init; }
}

public enum SetVersionStatus { Draft, Approved, Superseded }
public enum SetExportFormat { M3u8, Rekordbox }

public sealed record SetExportResponse(Guid SetId, int Version, SetExportFormat Format, string FileName,
    string MediaType, string Content, int IncludedCount, IReadOnlyList<SetExportSkippedTrack> SkippedTracks);
public sealed record SetExportSkippedTrack(int Position, Guid TrackId, string Artist, string Title);

public sealed record SetTrackResponse(int Position, Guid TrackId, string Artist, string Title,
    string Version, int DurationSeconds, decimal? Bpm, string? MusicalKey, int? Energy,
    SourceType Source, string Availability, bool IsLocked, double Compatibility,
    IReadOnlyList<string> Reasons, RightsResponse Rights);

public sealed record SetJourneysResponse(IReadOnlyList<SetJourneyResponse> Drafts);
public sealed record SetJourneyResponse(string Variant, string Label, string Description,
    IReadOnlyList<SetTrackResponse> Tracks, int DurationSeconds, IReadOnlyList<string> Warnings,
    int? HealthScore, string? HealthGrade, IReadOnlyList<SetHealthSubScoreResponse> SubScores,
    double OverlapWithBest, IReadOnlyList<string> Notes);

public sealed record SetResponse(Guid Id, string Name, int Revision, int Version,
    SetRequirementsRequest Requirements, int DurationSeconds, IReadOnlyList<SetTrackResponse> Tracks,
    IReadOnlyList<string> Warnings, DateTimeOffset UpdatedAt)
{
    public SetVersionStatus Status { get; init; }
    public int? ApprovedVersion { get; init; }
    public VersionOriginResponse Origin { get; init; } = new("unknown");
}

public sealed record SetSummaryResponse(Guid Id, string Name, int Revision, DateTimeOffset UpdatedAt);
public sealed record SetAlternativesResponse(Guid SetId, int Version, int Position, Guid CurrentTrackId,
    IReadOnlyList<SetAlternativeResponse> Items)
{
    public SetAlternativeResponse? Current { get; init; }
}
public sealed record SetEligibilityResponse(int LibraryCount, IReadOnlyList<SetEligibilityStep> Steps,
    int EligibleCount, string? BlockingFilter);
public sealed record SetEligibilityStep(string Filter, string Description, int RemainingCount);
public sealed record SetAlternativeResponse(Guid TrackId, string Artist, string Title, string Version,
    int DurationSeconds, decimal? Bpm, string? MusicalKey, int? Energy, string? Genre,
    double Score, double Transition, double EnergyFit, double DurationFit, IReadOnlyList<string> Reasons)
{
    public int? HealthScore { get; init; }
    public int? HealthDelta { get; init; }
}

public sealed record SetVersionResponse(int Version, DateTimeOffset CreatedAt)
{
    public VersionOriginResponse Origin { get; init; } = new("unknown");
    public SetVersionStatus Status { get; init; }
    public DateTimeOffset? ApprovedAt { get; init; }
}
public sealed record CapabilitiesResponse(string ApiVersion, string[] EnabledFeatures, string[] PlannedFeatures,
    int MaximumPageSize, int MaximumCsvRows, bool AudioOperationsAvailable, bool PromptInterpretationAvailable);
