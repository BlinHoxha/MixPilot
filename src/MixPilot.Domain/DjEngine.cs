namespace MixPilot.Domain;

/// <summary>Deterministic, bounded greedy planning. Durations use whole tracks, not audio overlaps.</summary>
public sealed class DjEngine
{
    public const int MaxTracks = 200;

    public LiveNextRanking RankNextTracks(TrackSnapshot current, IEnumerable<TrackSnapshot> library,
        LiveNextOptions request, DateTimeOffset now)
    {
        var requirements = new SetRequirements(1, current.Bpm is { } bpm ? bpm - request.BpmWindow : 0,
            current.Bpm is { } knownBpm ? knownBpm + request.BpmWindow : 1000,
            request.Genre, null, null, EnergyCurve.GradualBuild, SetMode.Planning, request.Territory,
            [.. request.PlayedTrackIds, current.Id]);
        var eligible = library.Where(t => IsEligible(t, requirements, now)).ToArray();
        int direction = request.EnergyDirection switch { "up" => 1, "down" => -1, _ => 0 };
        double? target = current.Energy is { } energy ? Math.Clamp(energy + direction, 1, 10) : null;
        bool strictDirection = direction != 0 && current.Energy is not null;
        var directional = strictDirection
            ? eligible.Where(t => direction > 0 ? t.Energy > current.Energy : t.Energy < current.Energy).ToArray()
            : [];
        bool fallback = strictDirection && directional.Length == 0;
        var ranked = (strictDirection && !fallback ? directional : eligible).Select(t =>
        {
            double transition = Compatibility(current, t);
            double fit = target is { } value ? 1 - Math.Abs(t.Energy!.Value - value) / 9 : 1;
            double rankingTransition = transition;
            if (strictDirection && !fallback)
            {
                double bpmScore = current.Bpm is { } valueBpm ? BpmScore(valueBpm, t.Bpm!.Value) : 0;
                double genre = string.Equals(current.Genre, t.Genre, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                rankingTransition = (0.4 * bpmScore + 0.3 * HarmonicScore(current.MusicalKey, t.MusicalKey) + 0.1 * genre) / 0.8;
            }
            return (Track: t, Transition: transition, Score: 0.7 * rankingTransition + 0.3 * fit);
        }).OrderByDescending(t => t.Score).ThenBy(t => t.Track.Id).Take(request.Limit);
        return new(eligible.Length, ranked.Select(t =>
        {
            string key = KeyReason(HarmonicScore(current.MusicalKey, t.Track.MusicalKey));
            string bpmReason = current.Bpm is { } value
                ? FormattableString.Invariant($"BPM {t.Track.Bpm!.Value - value:+0.##;-0.##;±0}") : "BPM unknown";
            string energyReason = current.Energy is null ? "Energy unknown" : $"Energy {current.Energy} → {t.Track.Energy}";
            return new RankedNextTrack(t.Track, Math.Round(t.Score, 3), Math.Round(t.Transition, 3), key,
                [bpmReason, key, energyReason]);
        }).ToArray()) { DirectionFallback = fallback };
    }

    public SetPlan Generate(IEnumerable<TrackSnapshot> candidates, SetRequirements requirements,
        DateTimeOffset now, IReadOnlyList<PlannedTrack>? existing = null, GenerationOptions? options = null)
    {
        var library = candidates.ToArray();
        var eligible = library.Where(t => IsEligible(t, requirements, now)).OrderBy(t => t.Id).ToList();
        var locked = (existing ?? []).Where(t => t.IsLocked).ToDictionary(t => t.Position);
        if (locked.Keys.Any(p => p < 1 || p > MaxTracks) ||
            locked.Values.Select(t => t.Track.Id).Distinct().Count() != locked.Count)
            throw new RuleViolation("invalid_locks", "Locked positions must be unique and within the set limit.");
        foreach (var item in locked.Values)
        {
            if (!eligible.Any(t => t.Id == item.Track.Id))
                throw new RuleViolation("locked_track_unavailable", "A locked track no longer satisfies the current library, rights or musical constraints.");
        }
        int budget = (int)Math.Floor(requirements.DurationSeconds * 1.1);
        if (locked.Values.Sum(t => eligible.Single(e => e.Id == t.Track.Id).DurationSeconds) > budget)
            throw new RuleViolation("locked_duration_exceeded", "Locked tracks exceed the requested duration budget.");
        var output = new List<PlannedTrack>();
        var used = new HashSet<Guid>();
        int elapsed = 0;
        for (int position = 1; position <= MaxTracks; position++)
        {
            TrackSnapshot? previous = output.LastOrDefault()?.Track;
            TrackSnapshot? chosen;
            bool isLocked = locked.TryGetValue(position, out var fixedTrack);
            if (isLocked)
                chosen = eligible.Single(t => t.Id == fixedTrack!.Track.Id);
            else
            {
                bool hasFutureLocks = locked.Keys.Any(p => p > position);
                if (elapsed >= requirements.DurationSeconds && !hasFutureLocks) break;
                int reserved = locked.Where(p => p.Key > position).Sum(p =>
                    eligible.Single(t => t.Id == p.Value.Track.Id).DurationSeconds);
                double progress = Math.Clamp(elapsed / (double)requirements.DurationSeconds, 0, 1);
                double targetEnergy = TargetEnergy(requirements, progress);
                double Score(TrackSnapshot t) => 0.65 * Compatibility(previous, t) +
                    0.35 * (1 - Math.Abs(t.Energy!.Value - targetEnergy) / 9.0) -
                    (options?.PenalizedTrackIds.Contains(t.Id) == true ? GenerationOptions.Penalty : 0);
                var open = eligible.Where(t => !used.Contains(t.Id) &&
                    (position != 1 || t.Id != options?.ForbiddenOpeningTrackId) &&
                    !locked.Values.Any(l => l.Track.Id == t.Id) && elapsed + reserved + t.DurationSeconds <= budget);
                chosen = open.OrderByDescending(Score).ThenBy(t => t.Id).FirstOrDefault();
                if (chosen is not null && options is { Preferred.Count: > 0 })
                    chosen = Prefer(open, chosen, previous, targetEnergy, options.Preferred, Score);
                if (chosen is null && hasFutureLocks)
                    throw new RuleViolation("locked_position_unreachable", "Not enough eligible tracks fit before a locked position. Unlock or move that track.");
            }
            if (chosen is null) break;
            used.Add(chosen.Id);
            elapsed += chosen.DurationSeconds;
            output.Add(new(position, chosen, isLocked, Math.Round(Compatibility(previous, chosen), 3),
                previous is null ? ["Opening track selected for the requested energy curve."] :
                [$"BPM difference: {Math.Abs(chosen.Bpm!.Value - previous.Bpm!.Value):0.##}.",
                 KeyReason(HarmonicScore(previous.MusicalKey, chosen.MusicalKey)),
                 $"Energy {chosen.Energy}/10; {requirements.EnergyCurve} progression."]));
        }
        if (output.Count == 0)
        {
            var diagnostic = DiagnoseEligibility(library, requirements, now);
            var index = diagnostic.Steps.ToList().FindIndex(s => s.RemainingCount == 0);
            var detail = index < 0 ? "No eligible tracks fit the requested duration budget." :
                $"No tracks match these requirements: 0 tracks left after {diagnostic.Steps[index].Description} " +
                $"({(index == 0 ? diagnostic.LibraryCount : diagnostic.Steps[index - 1].RemainingCount)} before).";
            throw new RuleViolation("no_eligible_tracks", detail);
        }
        var warnings = new List<string>();
        if (elapsed < requirements.DurationSeconds * 0.9)
            warnings.Add("The eligible library cannot fill the requested duration within the current constraints.");
        if (output.Count == MaxTracks) warnings.Add("The 200-track planning limit was reached.");
        if (output.Any(t => t.Track.MusicalKey is null)) warnings.Add("Some tracks lack key metadata; harmonic scoring is incomplete.");
        return new(requirements, output.ToArray(), warnings.ToArray());
    }

    /// <summary>The highest-scoring preferred candidate within the margin that adds no avoidable key clash, BPM jump or
    /// energy miss compared with the best candidate; otherwise the best candidate.</summary>
    private static TrackSnapshot Prefer(IEnumerable<TrackSnapshot> open, TrackSnapshot best, TrackSnapshot? previous,
        double targetEnergy, IReadOnlySet<Guid> preferred, Func<TrackSnapshot, double> score)
    {
        double floor = score(best) - RediscoveryRules.Margin;
        bool Safe(TrackSnapshot c) =>
            Math.Abs(c.Energy!.Value - targetEnergy) <= Math.Abs(best.Energy!.Value - targetEnergy) + 1 &&
            (previous is null ||
             !(HarmonicScore(previous.MusicalKey, c.MusicalKey) < 0.45 && HarmonicScore(previous.MusicalKey, best.MusicalKey) >= 0.45) &&
             !(Math.Abs(c.Bpm!.Value - previous.Bpm!.Value) > 6 && Math.Abs(best.Bpm!.Value - previous.Bpm!.Value) <= 6));
        return open.Where(t => preferred.Contains(t.Id) && score(t) >= floor && Safe(t))
            .OrderByDescending(score).ThenBy(t => t.Id).FirstOrDefault() ?? best;
    }

    /// <summary>Ordinary generation when <paramref name="history"/> is null; otherwise the Rediscovery preference with its protections.</summary>
    public SetPlan Generate(IEnumerable<TrackSnapshot> candidates, SetRequirements requirements, DateTimeOffset now,
        IReadOnlyList<PlannedTrack>? existing, RediscoveryHistory? history)
    {
        var library = candidates.ToArray();
        var ordinary = Generate(library, requirements, now, existing);
        return history is null ? ordinary : Apply(library, requirements, now, existing, ordinary, new(), history);
    }

    private SetPlan Apply(TrackSnapshot[] library, SetRequirements requirements, DateTimeOffset now,
        IReadOnlyList<PlannedTrack>? existing, SetPlan ordinary, GenerationOptions options, RediscoveryHistory history)
    {
        if (!history.Complete) return RediscoveryRules.NotApplied(ordinary, RediscoveryReason.UnreadableHistory, 0);
        var locked = (existing ?? []).Where(t => t.IsLocked).Select(t => t.Track.Id).ToHashSet();
        var matching = library.Where(t => history.Matches.ContainsKey(t.Id) && !locked.Contains(t.Id) && IsEligible(t, requirements, now))
            .Select(t => t.Id).ToHashSet();
        if (matching.Count == 0) return RediscoveryRules.NotApplied(ordinary, RediscoveryReason.NoMatchingTracks, 0);
        SetPlan preferred;
        try { preferred = Generate(library, requirements, now, existing, options with { Preferred = matching }); }
        catch (RuleViolation) { return RediscoveryRules.NotApplied(ordinary, RediscoveryReason.ConstraintsPreventIt, matching.Count); }
        return RediscoveryRules.Choose(ordinary, preferred, history.Matches, matching.Count);
    }

    public SetPlan GenerateVariant(IEnumerable<TrackSnapshot> candidates, SetRequirements requirements,
        DateTimeOffset now, string? variant, RediscoveryHistory? history = null)
    {
        if (variant is not (null or "best" or "opening" or "path"))
            throw new RuleViolation("validation_failed", "Variant must be best, opening or path.", 400);
        var library = candidates.ToArray();
        var best = Generate(library, requirements, now);
        return history is null ? Variation(library, requirements, now, variant ?? "best", best)
            : Rediscovered(library, requirements, now, variant ?? "best", best, history);
    }

    public IReadOnlyList<SetJourney> GenerateJourneys(IEnumerable<TrackSnapshot> candidates,
        SetRequirements requirements, DateTimeOffset now, RediscoveryHistory? history = null)
    {
        var library = candidates.ToArray();
        var best = Generate(library, requirements, now);
        return new[] { "best", "opening", "path" }
            .Select(variant => new SetJourney(variant, history is null ? Variation(library, requirements, now, variant, best)
                : Rediscovered(library, requirements, now, variant, best, history))).ToArray();
    }

    // Each draft is compared with its own ordinary equivalent, so one draft can keep the preference while another drops it.
    private SetPlan Rediscovered(TrackSnapshot[] library, SetRequirements requirements, DateTimeOffset now,
        string variant, SetPlan ordinaryBest, RediscoveryHistory history)
    {
        var best = Apply(library, requirements, now, null, ordinaryBest, new(), history);
        if (variant == "best") return best;
        // The ordinary equivalent is built exactly as this draft is: around the best journey that is shown (which differs from
        // the ordinary best when the preference changed it), with the same forbidden opener or penalised tracks, and without
        // the preference. The 10-point limit and the fallback therefore compare like with like.
        var ordinary = Variation(library, requirements, now, variant, best);
        // A library with one possible opener has no different opening, with or without the preference.
        if (ReferenceEquals(ordinary, best)) return best;
        GenerationOptions options = variant == "opening"
            ? new() { ForbiddenOpeningTrackId = best.Tracks[0].Track.Id }
            : new() { PenalizedTrackIds = best.Tracks.Select(t => t.Track.Id).ToHashSet() };
        return Apply(library, requirements, now, null, ordinary, options, history);
    }

    private SetPlan Variation(TrackSnapshot[] library, SetRequirements requirements, DateTimeOffset now,
        string variant, SetPlan best)
    {
        if (variant == "best") return best;
        if (variant == "opening")
        {
            var opener = best.Tracks[0].Track.Id;
            // A one-choice library still previews three drafts, with duplication reported by the caller.
            if (!library.Any(t => t.Id != opener && IsEligible(t, requirements, now) &&
                    t.DurationSeconds <= (int)Math.Floor(requirements.DurationSeconds * 1.1))) return best;
            return Generate(library, requirements, now, options: new() { ForbiddenOpeningTrackId = opener });
        }
        return Generate(library, requirements, now, options: new()
        { PenalizedTrackIds = best.Tracks.Select(t => t.Track.Id).ToHashSet() });
    }

    public IReadOnlyList<RankedAlternative> RankAlternatives(SetPlan plan, int position,
        IEnumerable<TrackSnapshot> candidates, DateTimeOffset now, int limit) =>
        RankAlternatives(plan, position, candidates, now, limit, out _);

    public IReadOnlyList<RankedAlternative> RankAlternatives(SetPlan plan, int position,
        IEnumerable<TrackSnapshot> candidates, DateTimeOffset now, int limit, out RankedAlternative? currentScore)
    {
        var ordered = plan.Tracks.OrderBy(t => t.Position).ToArray();
        var current = ordered.SingleOrDefault(t => t.Position == position)
            ?? throw new RuleViolation("not_found", "The position was not found.", 404);
        if (current.IsLocked)
            throw new RuleViolation("position_locked", "Unlock the position to get replacement suggestions.");
        var previous = ordered.SingleOrDefault(t => t.Position == position - 1)?.Track;
        var next = ordered.SingleOrDefault(t => t.Position == position + 1)?.Track;
        var used = ordered.Select(t => t.Track.Id).ToHashSet();
        var requirements = plan.Requirements;
        int budget = (int)Math.Floor(requirements.DurationSeconds * 1.1);
        int totalDuration = plan.DurationSeconds;
        double progress = Math.Clamp(ordered.Where(t => t.Position < position).Sum(t => t.Track.DurationSeconds)
            / (double)requirements.DurationSeconds, 0, 1);
        double target = TargetEnergy(requirements, progress);

        (TrackSnapshot Track, double Score, double Transition, double EnergyFit, double DurationFit) Score(TrackSnapshot c)
        {
            int neighbours = (previous is null ? 0 : 1) + (next is null ? 0 : 1);
            double transition = neighbours == 0 ? 1 :
                ((previous is null ? 0 : Compatibility(previous, c)) +
                 (next is null ? 0 : Compatibility(c, next))) / neighbours;
            double energyFit = 1 - Math.Abs(c.Energy!.Value - target) / 9;
            double durationFit = Math.Max(0, 1 - Math.Abs(c.DurationSeconds - current.Track.DurationSeconds)
                / (double)current.Track.DurationSeconds);
            double score = 0.55 * transition + 0.30 * energyFit + 0.15 * durationFit;
            return (c, score, transition, energyFit, durationFit);
        }
        RankedAlternative Report((TrackSnapshot Track, double Score, double Transition, double EnergyFit, double DurationFit) c) =>
            new(c.Track, Math.Round(c.Score, 3), Math.Round(c.Transition, 3),
                Math.Round(c.EnergyFit, 3), Math.Round(c.DurationFit, 3),
                AlternativeReasons(c.Track, current.Track, previous, next, target, requirements.EnergyCurve));

        currentScore = current.Track.Bpm is not null && current.Track.Energy is >= 1 and <= 10 && current.Track.DurationSeconds > 0
            ? Report(Score(current.Track)) : null;
        return candidates.Where(c => !used.Contains(c.Id) && IsEligible(c, requirements, now) &&
                (totalDuration - current.Track.DurationSeconds + c.DurationSeconds <= budget ||
                 c.DurationSeconds <= current.Track.DurationSeconds))
            .Select(Score)
            .OrderByDescending(c => c.Score).ThenBy(c => c.Track.Id).Take(limit)
            .Select(Report)
            .ToArray();
    }

    private static IReadOnlyList<string> AlternativeReasons(TrackSnapshot candidate, TrackSnapshot current,
        TrackSnapshot? previous, TrackSnapshot? next, double target, EnergyCurve curve)
    {
        var bpm = new List<string>();
        var keys = new List<string>();
        foreach (var (label, neighbour) in new[] { ("Previous", previous), ("Next", next) })
        {
            if (neighbour is null) continue;
            bpm.Add(neighbour.Bpm is null ? $"{label} BPM difference: unknown." :
                FormattableString.Invariant($"{label} BPM difference: {Math.Abs(candidate.Bpm!.Value - neighbour.Bpm.Value):0.##}."));
            double harmonic = label == "Previous"
                ? HarmonicScore(neighbour.MusicalKey, candidate.MusicalKey)
                : HarmonicScore(candidate.MusicalKey, neighbour.MusicalKey);
            keys.Add($"{label}: " + KeyReason(harmonic));
        }
        var reasons = new List<string>();
        if (bpm.Count > 0) { reasons.Add(string.Join(" ", bpm)); reasons.Add(string.Join(" ", keys)); }
        reasons.Add(FormattableString.Invariant($"Energy {candidate.Energy}/10; target {target:0.#} for {curve}."));
        reasons.Add(FormattableString.Invariant($"Duration difference: {candidate.DurationSeconds - current.DurationSeconds:+0;-0;0} seconds."));
        return reasons;
    }

    public static bool IsEligible(TrackSnapshot t, SetRequirements r, DateTimeOffset now) =>
        HasMetadata(t) && t.Rights.Allows(r.Mode, r.Territory, now) && MatchesBpm(t, r) &&
        MatchesText(t.Genre, r.Genre) && MatchesText(t.Mood, r.Mood) && MatchesVocals(t, r) &&
        !r.ExcludedTrackIds.Contains(t.Id);

    public static SetEligibility DiagnoseEligibility(IEnumerable<TrackSnapshot> candidates, SetRequirements r, DateTimeOffset now)
    {
        var remaining = candidates.ToList();
        int libraryCount = remaining.Count;
        var steps = new List<EligibilityStep>();
        void Apply(string filter, string description, Func<TrackSnapshot, bool> predicate)
        {
            remaining = remaining.Where(predicate).ToList();
            steps.Add(new(filter, description, remaining.Count));
        }
        Apply("metadata", "BPM, energy 1-10 and positive duration", HasMetadata);
        Apply("rights", $"Rights for {r.Mode} in {r.Territory} and the license window", t => t.Rights.Allows(r.Mode, r.Territory, now));
        Apply("bpm", FormattableString.Invariant($"BPM {r.MinBpm:0.##}-{r.MaxBpm:0.##}"), t => MatchesBpm(t, r));
        if (!string.IsNullOrWhiteSpace(r.Genre)) Apply("genre", $"Genre '{r.Genre}'", t => MatchesText(t.Genre, r.Genre));
        if (!string.IsNullOrWhiteSpace(r.Mood)) Apply("mood", $"Mood '{r.Mood}'", t => MatchesText(t.Mood, r.Mood));
        if (r.HasVocals is not null) Apply("vocals", r.HasVocals.Value ? "Vocals required" : "Instrumental only", t => MatchesVocals(t, r));
        if (r.ExcludedTrackIds.Length > 0) Apply("exclusions", "Excluded tracks", t => !r.ExcludedTrackIds.Contains(t.Id));
        return new(libraryCount, steps, remaining.Count, steps.FirstOrDefault(s => s.RemainingCount == 0)?.Filter);
    }

    private static bool HasMetadata(TrackSnapshot t) => t.Bpm is not null && t.Energy is >= 1 and <= 10 && t.DurationSeconds > 0;
    private static bool MatchesBpm(TrackSnapshot t, SetRequirements r) => t.Bpm >= r.MinBpm && t.Bpm <= r.MaxBpm;
    private static bool MatchesText(string? value, string? filter) => string.IsNullOrWhiteSpace(filter) || string.Equals(value, filter, StringComparison.OrdinalIgnoreCase);
    private static bool MatchesVocals(TrackSnapshot t, SetRequirements r) => r.HasVocals is null || t.HasVocals == r.HasVocals;

    public static double Compatibility(TrackSnapshot? from, TrackSnapshot to)
    {
        if (from is null) return 1;
        double bpm = from.Bpm is null || to.Bpm is null ? 0 : BpmScore(from.Bpm.Value, to.Bpm.Value);
        double energy = from.Energy is null || to.Energy is null ? 0 : 1 - Math.Abs(from.Energy.Value - to.Energy.Value) / 9.0;
        double genre = string.Equals(from.Genre, to.Genre, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        return 0.4 * bpm + 0.3 * HarmonicScore(from.MusicalKey, to.MusicalKey) + 0.2 * energy + 0.1 * genre;
    }

    public static double HarmonicScore(string? from, string? to)
    {
        if (!TryKey(from, out int a, out char modeA) || !TryKey(to, out int b, out char modeB)) return 0;
        int up = (b - a + 12) % 12;
        int distance = Math.Min(up, 12 - up);
        if (a == b && modeA == modeB) return 1;
        if (a == b || modeA == modeB && distance == 1) return 0.85;
        if (distance == 1) return 0.65;
        if (modeA == modeB)
        {
            if (distance == 2) return 0.55;
            if (up == 7) return 0.5;
            if (distance == 3) return 0.3;
        }
        return 0.15;
    }

    internal static double BpmScore(decimal from, decimal to) => Math.Max(0, 1 - (double)Math.Abs(to - from) / 16);

    internal static string KeyReason(double score) => score switch
    {
        >= 0.8 => "Compatible Camelot keys.",
        >= 0.45 => "Workable Camelot key change.",
        _ => "Key compatibility is limited or unknown."
    };

    internal static bool TryKey(string? key, out int number, out char mode)
    {
        number = 0; mode = ' ';
        if (key is null || key.Length is < 2 or > 3) return false;
        mode = char.ToUpperInvariant(key[^1]);
        return mode is 'A' or 'B' && int.TryParse(key[..^1], out number) && number is >= 1 and <= 12;
    }

    public static double TargetEnergy(SetRequirements requirements, double progress)
    {
        progress = Math.Clamp(progress, 0, 1);
        if (requirements.EnergyTargets is not { } points)
            return TargetEnergy(requirements.EnergyCurve, progress);
        if (progress <= points[0].At) return points[0].Energy;
        for (int i = 1; i < points.Length; i++)
        {
            if (progress > points[i].At) continue;
            var left = points[i - 1];
            var right = points[i];
            return left.Energy + (right.Energy - left.Energy) * (progress - left.At) / (right.At - left.At);
        }
        return points[^1].Energy;
    }

    internal static double TargetEnergy(EnergyCurve curve, double progress) => curve switch
    {
        EnergyCurve.WarmUp => 2 + 3 * progress,
        EnergyCurve.HighEnergy => 8.5,
        EnergyCurve.Wave => 5.5 + 2.5 * Math.Sin(progress * Math.PI * 4 - Math.PI / 2),
        EnergyCurve.PeakAndCooldown => progress < 0.7 ? 3 + progress / 0.7 * 6 : 9 - (progress - 0.7) / 0.3 * 5,
        _ => 3 + 6 * progress
    };
}
