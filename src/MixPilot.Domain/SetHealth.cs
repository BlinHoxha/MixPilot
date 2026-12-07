namespace MixPilot.Domain;

public sealed record HealthSubScore(string Name, int? Score, int Weight, string Explanation);
public sealed record HealthTrack(int Position, Guid TrackId, int? Energy, double TargetEnergy);
public sealed record HealthPrediction(int? Score, int? Delta);
public sealed record HealthTransition(int Position, Guid FromTrackId, Guid ToTrackId, string? FromKey,
    string? ToKey, double? Harmonic, string KeyReason, decimal? BpmDelta, double? Bpm,
    int? EnergyDelta, double Transition, IReadOnlyList<string> Flags);

/// <summary>A planning score from snapshot metadata, not audio analysis.</summary>
public sealed record SetHealth(int? Score, string? Grade, IReadOnlyList<HealthSubScore> SubScores,
    IReadOnlyList<HealthTransition> Transitions, IReadOnlyList<string> Warnings, IReadOnlyList<HealthTrack> Tracks)
{
    public const int HarmonicWeight = 35, EnergyWeight = 30, BpmWeight = 20, DiversityWeight = 15;

    public HealthPrediction CompareTo(SetHealth baseline) => new(Score, Score - baseline.Score);

    public static SetHealth PredictReplacement(SetPlan plan, int position, TrackSnapshot candidate)
    {
        var tracks = plan.Tracks.OrderBy(t => t.Position).ToArray();
        int index = Array.FindIndex(tracks, t => t.Position == position);
        if (index < 0) throw new RuleViolation("not_found", "The position was not found.", 404);
        tracks[index] = tracks[index] with
        {
            Track = candidate,
            Compatibility = Math.Round(DjEngine.Compatibility(index == 0 ? null : tracks[index - 1].Track, candidate), 3)
        };
        if (index + 1 < tracks.Length)
            tracks[index + 1] = tracks[index + 1] with
            { Compatibility = Math.Round(DjEngine.Compatibility(candidate, tracks[index + 1].Track), 3) };
        return Evaluate(plan with { Tracks = tracks });
    }

    public static SetHealth Evaluate(SetPlan plan)
    {
        var ordered = plan.Tracks.OrderBy(t => t.Position).ToArray();
        var transitions = new List<HealthTransition>();
        for (int i = 1; i < ordered.Length; i++)
        {
            var from = ordered[i - 1].Track;
            var to = ordered[i].Track;
            double? harmonic = ValidKey(from) && ValidKey(to) ? DjEngine.HarmonicScore(from.MusicalKey, to.MusicalKey) : null;
            decimal? delta = ValidBpm(from) && ValidBpm(to) ? to.Bpm - from.Bpm : null;
            double? bpm = delta is null ? null : DjEngine.BpmScore(from.Bpm!.Value, to.Bpm!.Value);
            int? energyDelta = ValidEnergy(from) && ValidEnergy(to) ? to.Energy - from.Energy : null;
            var flags = new List<string>();
            if (harmonic < 0.45) flags.Add("keyClash");
            if (Math.Abs(delta ?? 0) > 6) flags.Add("bpmJump");
            if (energyDelta <= -3) flags.Add("energyDrop");
            if (harmonic is null || delta is null || energyDelta is null) flags.Add("unknownMetadata");
            transitions.Add(new(ordered[i].Position, from.Id, to.Id, from.MusicalKey, to.MusicalKey,
                harmonic, DjEngine.KeyReason(harmonic ?? 0), delta, bpm, energyDelta, ordered[i].Compatibility, flags));
        }

        var harmonicValues = transitions.Where(t => t.Harmonic.HasValue).Select(t => t.Harmonic!.Value).ToArray();
        int compatible = harmonicValues.Count(h => h >= 0.8), workable = harmonicValues.Count(h => h is >= 0.45 and < 0.8);
        int unknown = transitions.Count - harmonicValues.Length;
        var harmonicScore = new HealthSubScore("harmonic", Percent(harmonicValues), HarmonicWeight,
            harmonicValues.Length == 0 ? NoTransitionsOrMetadata(transitions.Count, "valid key pairs") :
            $"{compatible} of {harmonicValues.Length} transitions compatible, {workable} workable, {harmonicValues.Length - compatible - workable} clashes" +
            (unknown > 0 ? $"; {unknown} with unknown key" : ""));

        var energyFits = new List<double>();
        var healthTracks = new List<HealthTrack>();
        double elapsed = 0, largestGap = -1, gapTarget = 0;
        PlannedTrack? gapTrack = null;
        foreach (var track in ordered)
        {
            double progress = Math.Clamp(elapsed / plan.Requirements.DurationSeconds, 0, 1);
            double target = DjEngine.TargetEnergy(plan.Requirements, progress);
            healthTracks.Add(new(track.Position, track.Track.Id, ValidEnergy(track.Track) ? track.Track.Energy : null,
                Math.Round(target, 2)));
            if (ValidEnergy(track.Track))
            {
                double gap = Math.Abs(track.Track.Energy!.Value - target);
                energyFits.Add(1 - gap / 9);
                if (gap > largestGap) { largestGap = gap; gapTrack = track; gapTarget = target; }
            }
            elapsed += track.Track.DurationSeconds;
        }
        string curve = plan.Requirements.EnergyTargets is not null ? "custom journey" : plan.Requirements.EnergyCurve switch
        {
            EnergyCurve.WarmUp => "Warm-up", EnergyCurve.HighEnergy => "High energy",
            EnergyCurve.PeakAndCooldown => "Peak & cooldown", EnergyCurve.Wave => "Wave", _ => "Progressive build"
        };
        var energyScore = new HealthSubScore("energy", Percent(energyFits), EnergyWeight,
            gapTrack is null ? "No tracks with energy 1-10." : FormattableString.Invariant(
                $"Follows {curve}; largest gap at position {gapTrack.Position} (energy {gapTrack.Track.Energy}, target {gapTarget:0.#})"));

        var bpmValues = transitions.Where(t => t.Bpm.HasValue).Select(t => t.Bpm!.Value).ToArray();
        var largestJump = transitions.Where(t => t.BpmDelta.HasValue).MaxBy(t => Math.Abs(t.BpmDelta!.Value));
        var bpmScore = new HealthSubScore("bpm", Percent(bpmValues), BpmWeight,
            largestJump is null ? NoTransitionsOrMetadata(transitions.Count, "valid BPM pairs") :
            Math.Abs(largestJump.BpmDelta!.Value) <= 6 ? "No BPM jumps" : FormattableString.Invariant(
                $"Largest jump {Math.Abs(largestJump.BpmDelta.Value):0.##} BPM (position {largestJump.Position})"));

        static string Artist(PlannedTrack t) => t.Track.Artist.Trim().ToLowerInvariant();
        var artists = ordered.GroupBy(Artist).ToArray();
        int repeats = ordered.Zip(ordered.Skip(1)).Count(pair => Artist(pair.First) == Artist(pair.Second));
        var mostRepeated = artists.OrderByDescending(a => a.Count()).FirstOrDefault();
        var diversityScore = new HealthSubScore("diversity", ordered.Length == 0 ? null :
            Round(Math.Clamp(100.0 * artists.Length / ordered.Length - 10 * repeats, 0, 100)), DiversityWeight,
            ordered.Length == 0 ? "No tracks to measure artist diversity." :
            $"{artists.Length} artists across {ordered.Length} tracks" +
            (mostRepeated?.Count() >= 2 ? $"; {mostRepeated.First().Track.Artist} appears {mostRepeated.Count()} times" : "") +
            (repeats > 0 ? $"; {repeats} back-to-back repeats" : ""));

        HealthSubScore[] scores = [harmonicScore, energyScore, bpmScore, diversityScore];
        var available = scores.Where(s => s.Score.HasValue).ToArray();
        int? overall = available.Length == 0 ? null : Round(available.Sum(s => (double)s.Score!.Value * s.Weight) / available.Sum(s => s.Weight));
        string? grade = overall switch { null => null, >= 85 => "excellent", >= 70 => "good", >= 55 => "fair", _ => "needsWork" };
        var warnings = new List<string>();
        int missingKeys = ordered.Count(t => !ValidKey(t.Track));
        int missingBpm = ordered.Count(t => !ValidBpm(t.Track));
        int missingEnergy = ordered.Count(t => !ValidEnergy(t.Track));
        if (missingKeys > 0) warnings.Add($"{missingKeys} tracks have no valid key; harmonic score uses {harmonicValues.Length} of {transitions.Count} transitions.");
        if (missingBpm > 0) warnings.Add($"{missingBpm} tracks have no valid BPM; BPM score uses {bpmValues.Length} of {transitions.Count} transitions.");
        if (missingEnergy > 0) warnings.Add($"{missingEnergy} tracks have no valid energy; energy score uses {energyFits.Count} of {ordered.Length} tracks.");
        return new(overall, grade, scores, transitions, warnings, healthTracks);
    }

    private static bool ValidKey(TrackSnapshot t) => DjEngine.TryKey(t.MusicalKey, out _, out _);
    private static bool ValidBpm(TrackSnapshot t) => t.Bpm is >= 20 and <= 300;
    private static bool ValidEnergy(TrackSnapshot t) => t.Energy is >= 1 and <= 10;
    private static int Round(double value) => (int)Math.Round(value, MidpointRounding.ToEven);
    private static int? Percent(IReadOnlyCollection<double> values) => values.Count == 0 ? null : Round(100 * values.Average());
    private static string NoTransitionsOrMetadata(int count, string metadata) =>
        count == 0 ? "No transitions to measure." : $"No transitions with {metadata}.";
}
