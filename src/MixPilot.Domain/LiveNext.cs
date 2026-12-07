namespace MixPilot.Domain;

public sealed record LiveNextOptions(string Territory, Guid[] PlayedTrackIds, string EnergyDirection = "hold",
    decimal BpmWindow = 6, string? Genre = null, int Limit = 5);
public sealed record RankedNextTrack(TrackSnapshot Track, double Score, double Transition,
    string KeyReason, IReadOnlyList<string> Reasons);
public sealed record LiveNextRanking(int EligibleCount, IReadOnlyList<RankedNextTrack> Items)
{
    public bool DirectionFallback { get; init; }
}
