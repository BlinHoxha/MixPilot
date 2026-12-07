using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using MixPilot.Application;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class EnergyCurveTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static SetRequirements Requirements(EnergyCurve curve = EnergyCurve.GradualBuild) =>
        new(1200, 120, 130, "House", null, null, curve, SetMode.Planning, "HU", []);
    private static TrackSnapshot Track(int id) => new(new Guid(id, 0, 0, new byte[8]),
        $"Artist {id}", $"Track {id}", "", 300, 124 + id % 3, "8A", 1 + (id - 1) % 10,
        "House", "", false, SourceKind.MyLibrary, null, new() { CanReference = true });

    // Independent copies of the pre-custom-curve formulas are the regression oracle.
    private static double Original(EnergyCurve curve, double p) => curve switch
    {
        EnergyCurve.WarmUp => 2 + 3 * p,
        EnergyCurve.HighEnergy => 8.5,
        EnergyCurve.Wave => 5.5 + 2.5 * Math.Sin(p * Math.PI * 4 - Math.PI / 2),
        EnergyCurve.PeakAndCooldown => p < 0.7 ? 3 + p / 0.7 * 6 : 9 - (p - 0.7) / 0.3 * 5,
        _ => 3 + 6 * p
    };

    [Fact]
    public void Presets_match_the_original_formulas_and_all_points_are_valid_requests()
    {
        var presets = EnergyCurvePresets.All();
        Assert.Equal(Enum.GetValues<EnergyCurve>(), presets.Select(p => p.Curve));
        Assert.Equal(new[] { "Progressive build", "Wave", "Peak & cooldown", "High energy", "Warm-up" },
            presets.Select(p => p.Label));
        Assert.Equal(4, presets.Count(p => p.Exact));
        foreach (var preset in presets)
        {
            var requirements = Requirements(preset.Curve);
            var custom = requirements with { EnergyTargets = preset.Points };
            var request = custom.Response();
            Assert.True(Validator.TryValidateObject(request, new ValidationContext(request), [], true));
            for (int i = 0; i <= 20; i++)
            {
                double progress = i / 20.0;
                Assert.Equal(Original(preset.Curve, progress), DjEngine.TargetEnergy(requirements, progress));
                if (preset.Exact)
                    Assert.InRange(Math.Abs(Original(preset.Curve, progress) - DjEngine.TargetEnergy(custom, progress)), 0, 1e-9);
            }
        }
        var wave = Assert.Single(presets, p => !p.Exact);
        Assert.Equal(12, wave.Points.Length);
        foreach (var (point, i) in wave.Points.Select((point, i) => (point, i)))
        {
            Assert.Equal(Math.Round(i / 11.0, 2), point.At);
            Assert.InRange(Math.Abs(Original(EnergyCurve.Wave, point.At) - point.Energy), 0, 0.005);
        }
    }

    [Theory]
    [InlineData(EnergyCurve.GradualBuild)]
    [InlineData(EnergyCurve.PeakAndCooldown)]
    [InlineData(EnergyCurve.HighEnergy)]
    [InlineData(EnergyCurve.WarmUp)]
    public void Exact_presets_preserve_generation_health_alternatives_and_journeys(EnergyCurve curve)
    {
        var library = Enumerable.Range(1, 30).Select(Track).ToArray();
        var requirements = Requirements(curve);
        var custom = requirements with { EnergyTargets = EnergyCurvePresets.All().Single(p => p.Curve == curve).Points };
        var engine = new DjEngine();
        var plan = engine.Generate(library, requirements, Now);
        var withPoints = engine.Generate(library, custom, Now);
        Assert.Equal(plan.Tracks.Select(t => t.Track.Id), withPoints.Tracks.Select(t => t.Track.Id));
        Assert.Equal(plan.Tracks.Select(t => t.Compatibility), withPoints.Tracks.Select(t => t.Compatibility));
        var health = SetHealth.Evaluate(plan);
        var customHealth = SetHealth.Evaluate(withPoints);
        Assert.Equal(health.Tracks.Select(t => t.TargetEnergy), customHealth.Tracks.Select(t => t.TargetEnergy));
        Assert.Equal(health.SubScores.Select(s => s.Score), customHealth.SubScores.Select(s => s.Score));
        var alternatives = engine.RankAlternatives(plan, 2, library, Now, 25);
        var customAlternatives = engine.RankAlternatives(withPoints, 2, library, Now, 25);
        Assert.NotEmpty(alternatives);
        Assert.Equal(alternatives.Select(t => t.Track.Id), customAlternatives.Select(t => t.Track.Id));
        Assert.Equal(alternatives.Select(t => t.Score), customAlternatives.Select(t => t.Score));
        Assert.Equal(alternatives.Select(t => t.EnergyFit), customAlternatives.Select(t => t.EnergyFit));
        var journeys = engine.GenerateJourneys(library, requirements, Now);
        var customJourneys = engine.GenerateJourneys(library, custom, Now);
        foreach (var (original, points) in journeys.Zip(customJourneys))
            Assert.Equal(original.Plan.Tracks.Select(t => t.Track.Id), points.Plan.Tracks.Select(t => t.Track.Id));
    }

    [Theory]
    [InlineData(-1, 4)]
    [InlineData(0, 4)]
    [InlineData(0.1, 5)]
    [InlineData(0.25, 6.5)]
    [InlineData(0.5, 9)]
    [InlineData(0.75, 6.5)]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    public void Custom_shape_interpolates_and_clamps(double progress, double expected)
    {
        var requirements = Requirements() with { EnergyTargets = [new(0, 4), new(0.5, 9), new(1, 4)] };
        Assert.Equal(expected, DjEngine.TargetEnergy(requirements, progress), 9);
    }

    [Fact]
    public void Custom_health_targets_and_score_use_elapsed_time_and_keep_full_precision()
    {
        var requirements = Requirements() with { EnergyTargets = [new(0, 4), new(0.5, 9), new(1, 4)] };
        var tracks = Enumerable.Range(1, 5).Select(i => new PlannedTrack(i, Track(i), false, 1, [])).ToArray();
        var health = SetHealth.Evaluate(new(requirements, tracks, []));
        // Includes a track starting at the end of the requested duration.
        Assert.Equal(new[] { 4.0, 6.5, 9.0, 6.5, 4.0 }, health.Tracks.Select(t => t.TargetEnergy));
        // Gaps 3, 4.5, 6, 2.5, 1: 100*(1 - 17/5/9) => 62.
        var energy = Assert.Single(health.SubScores, s => s.Name == "energy");
        Assert.Equal(62, energy.Score);
        Assert.StartsWith("Follows custom journey;", energy.Explanation);
    }

    [Fact]
    public void Custom_points_control_selection_and_replacement_ranking()
    {
        var library = new[] { Track(4), Track(9) with { Bpm = 125 } };
        var requirements = Requirements() with { DurationSeconds = 300, EnergyTargets = [new(0, 9), new(1, 9)] };
        var engine = new DjEngine();
        var custom = engine.Generate(library, requirements, Now);
        Assert.Equal(library[1].Id, Assert.Single(custom.Tracks).Track.Id);
        var regular = engine.Generate(library, requirements with { EnergyTargets = null }, Now);
        Assert.Equal(library[0].Id, Assert.Single(regular.Tracks).Track.Id);
        var alternatives = engine.RankAlternatives(regular with { Requirements = requirements }, 1,
            [Track(8) with { Bpm = 125 }, library[1]], Now, 10, out var current);
        Assert.Equal(library[1].Id, alternatives[0].Track.Id);
        Assert.Equal(1, alternatives[0].EnergyFit);
        Assert.Equal(Math.Round(1 - 5 / 9.0, 3), current!.EnergyFit);
    }

    [Fact]
    public void Legacy_plan_without_points_reads_as_the_original_preset()
    {
        var plan = new DjEngine().Generate(Enumerable.Range(1, 10).Select(Track), Requirements(EnergyCurve.Wave), Now);
        var json = JsonSerializer.SerializeToNode(plan)!;
        Assert.True(json["Requirements"]!.AsObject().Remove("EnergyTargets"));
        var legacy = json.Deserialize<SetPlan>()!;
        Assert.Null(legacy.Requirements.EnergyTargets);
        Assert.Null(legacy.Requirements.Response().EnergyTargets);
        Assert.Equal(plan.Tracks.Select(t => t.Track.Id), legacy.Tracks.Select(t => t.Track.Id));
        Assert.Equal(SetHealth.Evaluate(plan).Tracks, SetHealth.Evaluate(legacy).Tracks);
        for (int i = 0; i <= 20; i++)
            Assert.Equal(Original(EnergyCurve.Wave, i / 20.0), DjEngine.TargetEnergy(legacy.Requirements, i / 20.0));
    }

    [Theory]
    [InlineData(double.NaN, 4)]
    [InlineData(0, double.PositiveInfinity)]
    [InlineData(0.001, 4)]
    [InlineData(0, 4.001)]
    public void Invalid_numeric_values_are_rejected_before_mapping(double at, double energy)
    {
        var request = new SetRequirementsRequest { EnergyTargets = [new(at, energy), new(1, 5)] };
        Assert.False(Validator.TryValidateObject(request, new ValidationContext(request), [], true));
    }
}
