using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class JourneyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static SetRequirements Requirements => new(2100, 120, 130, "House", null, null,
        EnergyCurve.GradualBuild, SetMode.Planning, "HU", []);
    private static TrackSnapshot Track(int id, int energy = 5) => new(new Guid(id, 0, 0, new byte[8]),
        $"Artist {id}", $"Track {id}", "", 300, 124, "8A", energy, "House", "", false,
        SourceKind.MyLibrary, null, new() { CanReference = true });
    private static Guid[] Ids(SetPlan plan) => plan.Tracks.Select(t => t.Track.Id).ToArray();

    [Fact]
    public void Journeys_are_deterministic_and_diverge_on_a_large_library_without_changing_best()
    {
        var engine = new DjEngine();
        var library = Enumerable.Range(1, 40).Select(i => Track(i, 3 + (i - 1) % 6)).ToArray();
        var journeys = engine.GenerateJourneys(library, Requirements, Now);
        var reversed = engine.GenerateJourneys(library.Reverse(), Requirements, Now);
        Assert.Equal(new[] { "best", "opening", "path" }, journeys.Select(j => j.Variant));
        Assert.All(journeys, j => Assert.Equal(7, j.Plan.Tracks.Length));
        Assert.Equal(Ids(engine.Generate(library, Requirements, Now)), Ids(journeys[0].Plan));
        Assert.NotEqual(journeys[0].Plan.Tracks[0].Track.Id, journeys[1].Plan.Tracks[0].Track.Id);
        Assert.InRange(Ids(journeys[0].Plan).Intersect(Ids(journeys[2].Plan)).Count() / 7.0, 0, 0.6);
        foreach (var journey in journeys)
        {
            Assert.Equal(Ids(journey.Plan), Ids(reversed.Single(j => j.Variant == journey.Variant).Plan));
            Assert.Equal(Ids(journey.Plan), Ids(engine.GenerateVariant(library, Requirements, Now, journey.Variant)));
            Assert.Equal(7, Ids(journey.Plan).Distinct().Count());
            Assert.All(journey.Plan.Tracks, t => Assert.True(DjEngine.IsEligible(t.Track, Requirements, Now)));
        }
        Assert.Equal(Ids(journeys[0].Plan), Ids(engine.GenerateVariant(library, Requirements, Now, null)));
    }

    [Fact]
    public void Null_options_keep_the_existing_golden_order_and_scores()
    {
        var engine = new DjEngine();
        var library = Enumerable.Range(1, 8).Select(i => Track(i, i + 1)).ToArray();
        var requirements = Requirements with { DurationSeconds = 900 };
        var plan = engine.Generate(library, requirements, Now, options: null);
        Assert.Equal(new[] { Track(2).Id, Track(4).Id, Track(6).Id }, Ids(plan));
        Assert.Equal(new[] { 1.0, 0.956, 0.956 }, plan.Tracks.Select(t => t.Compatibility));
        Assert.Equal(900, plan.DurationSeconds);
        Assert.Empty(plan.Warnings);
        Assert.Equal(Ids(plan), Ids(engine.Generate(library, requirements, Now, options: new())));
    }

    [Fact]
    public void Opening_exclusion_only_affects_the_unlocked_first_position_and_penalties_keep_tracks_eligible()
    {
        var engine = new DjEngine();
        var library = new[] { Track(1), Track(2), Track(3) };
        var requirements = Requirements with { DurationSeconds = 900 };
        var options = new GenerationOptions { ForbiddenOpeningTrackId = library[0].Id };
        var opening = engine.Generate(library, requirements, Now, options: options);
        Assert.Equal(new[] { library[1].Id, library[0].Id, library[2].Id }, Ids(opening));
        var locked = new PlannedTrack(1, library[0], true, 1, []);
        var withLock = engine.Generate(library, requirements, Now, [locked], options);
        Assert.Equal(library[0].Id, withLock.Tracks[0].Track.Id);
        Assert.True(withLock.Tracks[0].IsLocked);
        var penalized = engine.Generate(library, requirements, Now, options: new()
        { PenalizedTrackIds = new HashSet<Guid> { library[0].Id } });
        Assert.Equal(new[] { library[1].Id, library[2].Id, library[0].Id }, Ids(penalized));
        Assert.All(penalized.Tracks, t => Assert.Equal(1, t.Compatibility));
    }

    [Fact]
    public void Penalty_is_exactly_point_fifteen_in_the_ranking_value()
    {
        var engine = new DjEngine();
        var preferred = Track(1, 3);
        var near = Track(2, 6); // energy-fit gap = .35 * 3 / 9 < .15
        var far = Track(3, 7); // energy-fit gap = .35 * 4 / 9 > .15
        var requirements = Requirements with { DurationSeconds = 300 };
        var options = new GenerationOptions { PenalizedTrackIds = new HashSet<Guid> { preferred.Id } };
        Assert.Equal(near.Id, Assert.Single(engine.Generate([preferred, near], requirements, Now, options: options).Tracks).Track.Id);
        Assert.Equal(preferred.Id, Assert.Single(engine.Generate([preferred, far], requirements, Now, options: options).Tracks).Track.Id);
    }

    [Fact]
    public void One_fitting_track_returns_duplicate_drafts_and_empty_libraries_retain_the_generation_error()
    {
        var engine = new DjEngine();
        var shortTrack = Track(1);
        var tooLong = Track(2) with { DurationSeconds = 1000 };
        var requirements = Requirements with { DurationSeconds = 300 };
        var journeys = engine.GenerateJourneys([shortTrack, tooLong], requirements, Now);
        Assert.All(journeys, j => Assert.Equal(new[] { shortTrack.Id }, Ids(j.Plan)));
        Assert.Equal("no_eligible_tracks", Assert.Throws<RuleViolation>(() =>
            engine.GenerateJourneys([], requirements, Now)).Code);
        Assert.Equal("validation_failed", Assert.Throws<RuleViolation>(() =>
            engine.GenerateVariant([shortTrack], requirements, Now, "unknown")).Code);
    }
}
