using System.Globalization;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class SetHealthTests
{
    private static TrackSnapshot Track(int id, string? key = "8A", decimal? bpm = 120, int? energy = 3,
        string? artist = null) => new(new Guid(id, 0, 0, new byte[8]), artist ?? $"Artist {id}", $"Track {id}",
        "", 300, bpm, key, energy, "House", "", null, SourceKind.MyLibrary, null, new());
    private static SetPlan Plan(params TrackSnapshot[] tracks) => new(
        new(Math.Max(300, tracks.Length * 300), 20, 300, null, null, null, EnergyCurve.GradualBuild, SetMode.Planning, "HU", []),
        tracks.Select((t, i) => new PlannedTrack(i + 1, t, false, 0.321, [])).ToArray(), []);

    [Fact]
    public void Arithmetic_weights_and_explanations_are_hand_computed()
    {
        var result = SetHealth.Evaluate(Plan(Track(1, "8A", 120, 3, " Alpha "),
            Track(2, "9A", 124, 5, "alpha"), Track(3, "11A", 140, 7, "Beta")));
        // Harmonic mean (.85+.55)/2=70%; energy targets 3,5,7 => 100%.
        // BPM (.75+0)/2 => 38%; diversity 100*2/3-10=56.67 => 57%.
        // Overall (70*35+100*30+38*20+57*15)/100=70.65 => 71.
        Assert.Equal(new int?[] { 70, 100, 38, 57 }, result.SubScores.Select(s => s.Score));
        Assert.Equal(new[] { "harmonic", "energy", "bpm", "diversity" }, result.SubScores.Select(s => s.Name));
        Assert.Equal(new[] { 35, 30, 20, 15 }, result.SubScores.Select(s => s.Weight));
        Assert.Equal(71, result.Score);
        Assert.Equal("good", result.Grade);
        Assert.Equal("1 of 2 transitions compatible, 1 workable, 0 clashes", result.SubScores[0].Explanation);
        Assert.Equal("Follows Progressive build; largest gap at position 1 (energy 3, target 3)", result.SubScores[1].Explanation);
        Assert.Equal("Largest jump 16 BPM (position 3)", result.SubScores[2].Explanation);
        Assert.Equal("2 artists across 3 tracks;  Alpha  appears 2 times; 1 back-to-back repeats", result.SubScores[3].Explanation);
        Assert.Empty(result.Warnings);
        Assert.Equal("Compatible Camelot keys.", result.Transitions[0].KeyReason);
        Assert.Equal("Workable Camelot key change.", result.Transitions[1].KeyReason);
    }

    [Fact]
    public void Missing_keys_redistribute_weight_and_report_coverage()
    {
        var result = SetHealth.Evaluate(Plan(Track(1, null), Track(2, "13A", 128, 6)));
        // Targets 3 and 6 => energy 100; BPM 1-8/16=.5 => 50; diversity 100.
        // Available weight 65 => (100*30+50*20+100*15)/65=84.615 => 85.
        Assert.Equal(new int?[] { null, 100, 50, 100 }, result.SubScores.Select(s => s.Score));
        Assert.Equal(85, result.Score);
        Assert.Equal("excellent", result.Grade);
        Assert.Equal("No transitions with valid key pairs.", result.SubScores[0].Explanation);
        Assert.Contains("2 tracks have no valid key; harmonic score uses 0 of 1 transitions.", result.Warnings);
        Assert.Equal(new[] { "bpmJump", "unknownMetadata" }, Assert.Single(result.Transitions).Flags);
        Assert.Null(result.Transitions[0].Harmonic);
    }

    [Fact]
    public void Single_track_and_empty_plan_handle_unavailable_inputs()
    {
        var single = SetHealth.Evaluate(Plan(Track(1)));
        Assert.Equal(new int?[] { null, 100, null, 100 }, single.SubScores.Select(s => s.Score));
        Assert.Equal(100, single.Score);
        Assert.Empty(single.Transitions);
        Assert.Equal("No transitions to measure.", single.SubScores[0].Explanation);
        var empty = SetHealth.Evaluate(Plan());
        Assert.All(empty.SubScores, s => { Assert.Null(s.Score); Assert.NotEmpty(s.Explanation); });
        Assert.Null(empty.Score);
        Assert.Null(empty.Grade);
        Assert.Empty(empty.Transitions);
    }

    [Fact]
    public void Empty_metadata_and_invalid_values_are_unavailable_and_flagged()
    {
        var result = SetHealth.Evaluate(Plan(Track(1, null, null, null), Track(2, "bad", 0, 11)));
        Assert.Equal(new int?[] { null, null, null, 100 }, result.SubScores.Select(s => s.Score));
        Assert.Equal(100, result.Score); // Only artist diversity is available; coverage is explicit.
        var transition = Assert.Single(result.Transitions);
        Assert.Null(transition.Harmonic);
        Assert.Null(transition.BpmDelta);
        Assert.Null(transition.Bpm);
        Assert.Null(transition.EnergyDelta);
        Assert.Equal(new[] { "unknownMetadata" }, transition.Flags);
        Assert.Equal(3, result.Warnings.Count);
        Assert.Equal("No tracks with energy 1-10.", result.SubScores[1].Explanation);
        Assert.Equal("No transitions with valid BPM pairs.", result.SubScores[2].Explanation);
    }

    [Fact]
    public void Transitions_sort_positions_keep_signed_deltas_stored_compatibility_and_flag_order()
    {
        var plan = Plan(Track(1, "8A", 130, 8), Track(2, "2B", 120, 5), Track(3, null, 127, null));
        var result = SetHealth.Evaluate(plan with { Tracks = plan.Tracks.Reverse().ToArray() });
        var first = result.Transitions[0];
        Assert.Equal(2, first.Position);
        Assert.Equal(plan.Tracks[0].Track.Id, first.FromTrackId);
        Assert.Equal(plan.Tracks[1].Track.Id, first.ToTrackId);
        Assert.Equal("8A", first.FromKey);
        Assert.Equal("2B", first.ToKey);
        Assert.Equal(0.15, first.Harmonic);
        Assert.Equal(-10m, first.BpmDelta);
        Assert.Equal(0.375, first.Bpm);
        Assert.Equal(-3, first.EnergyDelta);
        Assert.Equal(0.321, first.Transition);
        Assert.Equal(new[] { "keyClash", "bpmJump", "energyDrop" }, first.Flags);
        Assert.Equal("Key compatibility is limited or unknown.", first.KeyReason);
        Assert.Equal(new[] { "bpmJump", "unknownMetadata" }, result.Transitions[1].Flags);
        Assert.Contains("1 tracks have no valid key; harmonic score uses 1 of 2 transitions.", result.Warnings);
    }

    [Theory]
    [InlineData(6, -2, false, false)]
    [InlineData(6.01, -3, true, true)]
    public void Flag_thresholds_are_strict_for_bpm_and_inclusive_for_energy(double delta, int energyDelta, bool jump, bool drop)
    {
        var result = SetHealth.Evaluate(Plan(Track(1, energy: 8), Track(2, bpm: 120 + (decimal)delta, energy: 8 + energyDelta)));
        Assert.Equal(jump, result.Transitions[0].Flags.Contains("bpmJump"));
        Assert.Equal(drop, result.Transitions[0].Flags.Contains("energyDrop"));
        if (!jump) Assert.Equal("No BPM jumps", result.SubScores[2].Explanation);
    }

    [Theory]
    [InlineData(20, "excellent", 100)]
    [InlineData(17, "excellent", 85)]
    [InlineData(16, "good", 80)]
    [InlineData(14, "good", 70)]
    [InlineData(13, "fair", 65)]
    [InlineData(11, "fair", 55)]
    [InlineData(10, "needsWork", 50)]
    public void Grade_boundaries_use_available_scores(int artistCount, string grade, int score)
    {
        // Diversity only: 20 tracks, no adjacent repeats, score=100*distinct/20.
        var tracks = Enumerable.Range(0, 20).Select(i => Track(i + 1, null, null, null, $"Artist {i % artistCount}")).ToArray();
        var result = SetHealth.Evaluate(Plan(tracks));
        Assert.Equal(score, result.Score);
        Assert.Equal(grade, result.Grade);
    }

    [Fact]
    public void Diversity_clamps_repeats_and_does_not_split_collaborations()
    {
        var repeated = SetHealth.Evaluate(Plan(Enumerable.Range(1, 10).Select(i => Track(i, artist: "Same")).ToArray()));
        Assert.Equal(0, repeated.SubScores[3].Score); // 10% distinct - 9*10 penalty => clamp 0.
        var collaborations = SetHealth.Evaluate(Plan(Track(1, artist: "A & B"), Track(2, artist: "A"), Track(3, artist: "B")));
        Assert.Equal(100, collaborations.SubScores[3].Score);
    }

    [Fact]
    public void Score_rounding_uses_midpoints_to_even()
    {
        // One six-BPM transition: (1-6/16)*100=62.5 => 62, not 63.
        var result = SetHealth.Evaluate(Plan(Track(1), Track(2, bpm: 126)));
        Assert.Equal(62, result.SubScores[2].Score);
        Assert.Equal("No BPM jumps", result.SubScores[2].Explanation);
    }

    [Fact]
    public void Smooth_eight_track_order_beats_the_same_tracks_shuffled_by_at_least_twenty_points()
    {
        int[] energies = [3, 4, 4, 5, 6, 7, 7, 8];
        var tracks = Enumerable.Range(0, 8).Select(i => Track(i + 1, $"{i + 1}A", 120 + i * 2, energies[i])).ToArray();
        var smooth = SetHealth.Evaluate(Plan(tracks));
        var shuffled = SetHealth.Evaluate(Plan(new[] { 0, 4, 1, 5, 2, 6, 3, 7 }.Select(i => tracks[i]).ToArray()));
        // Smooth: harmonic85, energy97 (total gap2/72), BPM88, diversity100 => 91.
        // Shuffled: harmonic21 (1.5/7), energy87 (gap9.5/72), BPM55 (3.875/7), diversity100 => 59.
        Assert.Equal(new int?[] { 85, 97, 88, 100 }, smooth.SubScores.Select(s => s.Score));
        Assert.Equal(new int?[] { 21, 87, 55, 100 }, shuffled.SubScores.Select(s => s.Score));
        Assert.Equal(91, smooth.Score);
        Assert.Equal(59, shuffled.Score);
        Assert.True(smooth.Score - shuffled.Score >= 20);
    }

    [Theory]
    [InlineData(EnergyCurve.GradualBuild, 9)]
    [InlineData(EnergyCurve.WarmUp, 5)]
    [InlineData(EnergyCurve.HighEnergy, 8.5)]
    [InlineData(EnergyCurve.Wave, 3)]
    [InlineData(EnergyCurve.PeakAndCooldown, 4)]
    public void Energy_uses_elapsed_before_even_for_missing_metadata_and_clamps_progress(EnergyCurve curve, double target)
    {
        var plan = Plan(Track(1, energy: null) with { DurationSeconds = 900 }, Track(2, energy: 5));
        var result = SetHealth.Evaluate(plan with { Requirements = plan.Requirements with { DurationSeconds = 300, EnergyCurve = curve } });
        Assert.Equal((int)Math.Round(100 * (1 - Math.Abs(5 - target) / 9)), result.SubScores[1].Score);
    }

    [Fact]
    public void Explanation_numbers_are_culture_independent()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("hu-HU");
            var plan = Plan(Track(1), Track(2, bpm: 128.25m));
            var result = SetHealth.Evaluate(plan with { Requirements = plan.Requirements with { EnergyCurve = EnergyCurve.HighEnergy } });
            Assert.Contains("target 8.5", result.SubScores[1].Explanation);
            Assert.Equal("Largest jump 8.25 BPM (position 2)", result.SubScores[2].Explanation);
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Theory]
    [InlineData(EnergyCurve.GradualBuild, "Progressive build", 3, 4.5, 7.5, 9, 96)]
    [InlineData(EnergyCurve.WarmUp, "Warm-up", 2, 2.75, 4.25, 5, 78)]
    [InlineData(EnergyCurve.HighEnergy, "High energy", 8.5, 8.5, 8.5, 8.5, 61)]
    [InlineData(EnergyCurve.Wave, "Wave", 3, 8, 8, 3, 85)]
    [InlineData(EnergyCurve.PeakAndCooldown, "Peak & cooldown", 3, 5.14, 8.17, 4, 95)]
    public void Track_targets_and_curve_labels_match_the_energy_score(EnergyCurve curve, string label,
        double first, double second, double third, double fourth, int score)
    {
        // Elapsed-before / 400 = 0, .25, .75, 1; energies 3,5,7,unknown.
        // Targets: gradual 3+6p; warm-up 2+3p; high 8.5; wave 5.5+2.5sin(4πp-π/2).
        // Peak: 3+6p/.7 before .7, then 9-5(p-.7)/.3 => 3,36/7,49/6,4.
        // Energy total gaps = 1,6,10.5,4,55/42 respectively; score=round(100*(1-gap/27)).
        var plan = Plan(Track(1) with { DurationSeconds = 100 },
            Track(2, energy: 5) with { DurationSeconds = 200 },
            Track(3, energy: 7) with { DurationSeconds = 100 }, Track(4, energy: null));
        plan = plan with { Requirements = plan.Requirements with { DurationSeconds = 400, EnergyCurve = curve } };
        var result = SetHealth.Evaluate(plan with { Tracks = plan.Tracks.Reverse().ToArray() });
        Assert.Equal(new[] { first, second, third, fourth }, result.Tracks.Select(t => t.TargetEnergy));
        Assert.Equal(new[] { 1, 2, 3, 4 }, result.Tracks.Select(t => t.Position));
        Assert.Equal(plan.Tracks.Select(t => t.Track.Id), result.Tracks.Select(t => t.TrackId));
        Assert.Equal(new int?[] { 3, 5, 7, null }, result.Tracks.Select(t => t.Energy));
        Assert.Equal(score, result.SubScores[1].Score);
        Assert.StartsWith($"Follows {label};", result.SubScores[1].Explanation);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(11)]
    public void Invalid_energy_is_null_in_track_details(int? energy)
    {
        var result = SetHealth.Evaluate(Plan(Track(1, energy: energy)));
        Assert.Null(Assert.Single(result.Tracks).Energy);
        Assert.Equal(3, result.Tracks[0].TargetEnergy);
    }

    [Fact]
    public void Replacement_health_is_hand_computed_and_keeps_the_saved_plan_unchanged()
    {
        var plan = Plan(Track(1, "8A", 120, 3, "Alpha"), Track(2, "9A", 124, 5, "alpha"),
            Track(3, "11A", 140, 7, "Beta"));
        var candidate = Track(4, "10A", 128, 6, "Gamma") with { DurationSeconds = 150 };
        var original = plan.Tracks.ToArray();
        var baseline = SetHealth.Evaluate(plan);
        var prediction = SetHealth.PredictReplacement(plan with { Tracks = plan.Tracks.Reverse().ToArray() }, 2, candidate);
        // Harmonic (.55+.85)/2=70; targets 3,5,6: gap 0+1+1 => energy 93.
        // BPM (.5+.25)/2 => 38; diversity 100. Overall 75, up from 71.
        Assert.Equal(new int?[] { 70, 93, 38, 100 }, prediction.SubScores.Select(s => s.Score));
        Assert.Equal(new HealthPrediction(75, 4), prediction.CompareTo(baseline));
        Assert.Equal(new[] { 3.0, 5.0, 6.0 }, prediction.Tracks.Select(t => t.TargetEnergy));
        Assert.Equal(candidate.Id, prediction.Tracks[1].TrackId);
        Assert.Equal(new[] { 0.598, 0.633 }, prediction.Transitions.Select(t => t.Transition));
        Assert.Equal(original, plan.Tracks);
        Assert.All(plan.Tracks, t => Assert.Equal(0.321, t.Compatibility));
    }

    [Fact]
    public void Health_delta_is_null_if_either_score_is_unavailable()
    {
        var unavailable = SetHealth.Evaluate(Plan());
        var available = SetHealth.Evaluate(Plan(Track(1)));
        Assert.Equal(new HealthPrediction(null, null), unavailable.CompareTo(available));
        Assert.Equal(new HealthPrediction(100, null), available.CompareTo(unavailable));
        Assert.Equal(new HealthPrediction(null, null), unavailable.CompareTo(unavailable));
        Assert.Equal(new HealthPrediction(100, 0), available.CompareTo(available));
        Assert.Empty(unavailable.Tracks);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void Prediction_recomputes_only_the_two_affected_compatibilities(int position)
    {
        var plan = Plan(Track(1), Track(2), Track(3), Track(4));
        var prediction = SetHealth.PredictReplacement(plan, position, Track(5, "10A", 128, 7));
        // Each affected edge: .4*.5 + .3*.55 + .2*(5/9) + .1 = .576111... => .576.
        Assert.All(prediction.Transitions, t =>
            Assert.Equal(t.Position == position || t.Position == position + 1 ? 0.576 : 0.321, t.Transition));
        Assert.Equal(plan.Tracks.Where(t => t.Position != position).Select(t => (t.Position, t.Track.Id, t.Track.Energy)),
            prediction.Tracks.Where(t => t.Position != position).Select(t => (t.Position, t.TrackId, t.Energy)));
    }

    [Fact]
    public void Single_track_prediction_has_no_transitions_and_can_reduce_health()
    {
        var plan = Plan(Track(1));
        var prediction = SetHealth.PredictReplacement(plan, 1, Track(2, energy: 9));
        // Energy 100*(1-6/9) => 33; diversity 100 => round((33*30+100*15)/45)=55.
        Assert.Equal(new HealthPrediction(55, -45), prediction.CompareTo(SetHealth.Evaluate(plan)));
        Assert.Empty(prediction.Transitions);
        Assert.Equal(Track(2).Id, Assert.Single(prediction.Tracks).TrackId);
    }
}
