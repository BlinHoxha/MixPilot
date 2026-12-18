using System.ComponentModel.DataAnnotations;

namespace MixPilot.Contracts;

public sealed record EnergyPointRequest(double At, double Energy);
public sealed record EnergyCurvePresetResponse(EnergyCurveType Curve, string Label, bool Exact,
    IReadOnlyList<EnergyPointRequest> Points);

public enum RediscoveryCategoryType { NeverUsed, RecentlyImported, Forgotten, Underused }
public enum RediscoveryStatusType { Applied, NotApplied }
public enum RediscoveryReasonType { UnreadableHistory, NoMatchingTracks, ConstraintsPreventIt, HealthProtection }

/// <summary>Opt-in preference for tracks that saved sets have neglected. Saved-set usage, never playback.</summary>
public sealed class RediscoveryRequest : IValidatableObject
{
    [Required] public RediscoveryCategoryType[] Categories { get; init; } = [];
    [EnumDataType(typeof(LibraryInsightScope))] public LibraryInsightScope Scope { get; init; } = LibraryInsightScope.Eligible;
    [Range(7, 730)] public int ForgottenDays { get; init; } = 90;
    [Range(1, 365)] public int RecentImportDays { get; init; } = 30;
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (Categories is not { Length: > 0 and <= 4 } || Categories.Distinct().Count() != Categories.Length ||
            Categories.Any(c => !Enum.IsDefined(c)))
            yield return new("Categories must name one to four different Rediscovery categories.", [nameof(Categories)]);
    }
}

public sealed record RediscoveryResponse(RediscoveryStatusType Status, RediscoveryReasonType? Reason, string Basis, string Message,
    int MatchingEligibleTracks, int SelectedTracks, int? HealthScore, int? OrdinaryHealthScore);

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
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? EnergyProfileId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RediscoveryRequest? Rediscovery { get; init; }
    [EnumDataType(typeof(PlanningMode))] public PlanningMode Mode { get; init; } = PlanningMode.Planning;
    [Required, RegularExpression("^[A-Z]{2}$")] public string Territory { get; init; } = "HU";
    [Required, MaxLength(1000)] public Guid[] ExcludedTrackIds { get; init; } = [];
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (MinBpm > MaxBpm) yield return new("MinBpm cannot exceed MaxBpm.", [nameof(MinBpm)]);
        if (EnergyProfileId is not null && EnergyTargets is not null)
            yield return new("Supply either EnergyProfileId or EnergyTargets, not both.", [nameof(EnergyProfileId)]);
        if (EnergyTargets is not { } points) yield break;
        foreach (var error in EnergyPointsValidator.Validate(points, nameof(EnergyTargets))) yield return error;
    }
}

public sealed class GenerateSetRequest : IValidatableObject
{
    [StringLength(150)] public string? Name { get; init; }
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

public sealed class RenameSetRequest : IValidatableObject
{
    [Required] public string Name { get; init; } = "";
    [Range(1, int.MaxValue)] public int ExpectedRevision { get; init; }
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > 150 || Name.Any(char.IsControl))
            yield return new("Name must contain 1-150 characters after trimming and no control characters.", [nameof(Name)]);
    }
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
    IReadOnlyList<string> Reasons, RightsResponse Rights)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RediscoveryCategoryType? Rediscovery { get; init; }
}

public sealed record SetJourneysResponse(IReadOnlyList<SetJourneyResponse> Drafts);
public sealed record SetJourneyResponse(string Variant, string Label, string Description,
    IReadOnlyList<SetTrackResponse> Tracks, int DurationSeconds, IReadOnlyList<string> Warnings,
    int? HealthScore, string? HealthGrade, IReadOnlyList<SetHealthSubScoreResponse> SubScores,
    double OverlapWithBest, IReadOnlyList<string> Notes)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RediscoveryResponse? Rediscovery { get; init; }
}

public sealed record SetResponse(Guid Id, string Name, int Revision, int Version,
    SetRequirementsRequest Requirements, int DurationSeconds, IReadOnlyList<SetTrackResponse> Tracks,
    IReadOnlyList<string> Warnings, DateTimeOffset UpdatedAt)
{
    public SetVersionStatus Status { get; init; }
    public int? ApprovedVersion { get; init; }
    public VersionOriginResponse Origin { get; init; } = new("unknown");
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RediscoveryResponse? Rediscovery { get; init; }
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
