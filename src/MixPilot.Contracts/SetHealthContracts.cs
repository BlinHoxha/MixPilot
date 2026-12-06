namespace MixPilot.Contracts;

public sealed record SetHealthWeightsResponse(int Harmonic, int Energy, int Bpm, int Diversity);
public sealed record SetHealthResponse(Guid SetId, int Version, int? Score, string? Grade,
    SetHealthWeightsResponse Weights, IReadOnlyList<SetHealthSubScoreResponse> SubScores,
    IReadOnlyList<SetHealthTransitionResponse> Transitions, IReadOnlyList<string> Warnings,
    IReadOnlyList<SetHealthTrackResponse> Tracks);
public sealed record SetHealthTrackResponse(int Position, Guid TrackId, int? Energy, double TargetEnergy);
public sealed record SetHealthSubScoreResponse(string Name, int? Score, int Weight, string Explanation);
public sealed record SetHealthTransitionResponse(int Position, Guid FromTrackId, Guid ToTrackId, string? FromKey,
    string? ToKey, double? Harmonic, string KeyReason, decimal? BpmDelta, double? Bpm,
    int? EnergyDelta, double Transition, IReadOnlyList<string> Flags);
