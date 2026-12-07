using System.ComponentModel.DataAnnotations;

namespace MixPilot.Contracts;

public sealed class LiveNextRequest : IValidatableObject
{
    [Required] public Guid CurrentTrackId { get; init; }
    [Required, MaxLength(500)] public Guid[] PlayedTrackIds { get; init; } = [];
    [Required, RegularExpression("^(up|hold|down)$")] public string EnergyDirection { get; init; } = "hold";
    [Range(typeof(decimal), "0", "20", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)]
    public decimal BpmWindow { get; init; } = 6;
    [StringLength(100)] public string? Genre { get; init; }
    [Required, RegularExpression("^[A-Z]{2}$")] public string Territory { get; init; } = "";
    [Range(1, 10)] public int Limit { get; init; } = 5;

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (CurrentTrackId == Guid.Empty)
            yield return new("CurrentTrackId is required.", [nameof(CurrentTrackId)]);
    }
}

public sealed record LiveNextResponse(Guid CurrentTrackId, string EnergyDirection, int EligibleCount,
    IReadOnlyList<LiveNextItemResponse> Items)
{
    public bool DirectionFallback { get; init; }
}
public sealed record LiveNextItemResponse(Guid TrackId, string Artist, string Title, string Version,
    int DurationSeconds, decimal? Bpm, string? MusicalKey, int? Energy, string Genre,
    double Score, double Transition, string KeyReason, IReadOnlyList<string> Reasons);
