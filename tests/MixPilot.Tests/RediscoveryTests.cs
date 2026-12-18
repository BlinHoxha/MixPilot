using System.Text.Json;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class RediscoveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly RediscoveryCategory[] All = Enum.GetValues<RediscoveryCategory>();
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    private static TrackSnapshot Track(int n, decimal bpm = 128, string? key = "8A", int energy = 5, string genre = "House", int seconds = 300) =>
        new(Id(n), $"Artist {n}", $"Track {n}", "", seconds, bpm, key, energy, genre, "", false, SourceKind.MyLibrary, null,
            new RightsProfile { CanReference = true });
    private static SetRequirements Requirements(int seconds = 600, EnergyPoint[]? targets = null) =>
        new(seconds, 100, 150, null, null, null, EnergyCurve.GradualBuild, SetMode.Planning, "HU", [])
        { EnergyTargets = targets ?? [new(0, 5), new(1, 5)], Rediscovery = new(All, InsightScope.Eligible, 90, 30) };
    private static RediscoveryHistory History(params int[] preferred) =>
        new(true, preferred.ToDictionary(Id, _ => RediscoveryCategory.NeverUsed));

    // The first position is locked, so the choice under test is the second one. This is the selection step alone: the
    // whole-set protections are tested separately, and must not be able to hide a selection fault here.
    private static Guid Second(TrackSnapshot first, TrackSnapshot[] candidates, params int[] preferred)
    {
        PlannedTrack[] locked = [new(1, first, true, 1, [])];
        var options = new GenerationOptions { Preferred = preferred.Select(Id).ToHashSet() };
        return new DjEngine().Generate([first, .. candidates], Requirements(), Now, locked, options).Tracks[1].Track.Id;
    }

    [Fact]
    public void A_preferred_track_wins_only_inside_the_margin()
    {
        var first = Track(1);
        Assert.Equal(Id(3), Second(first, [Track(2), Track(3, key: "8B")], 3));   // 0.029 below the best
        Assert.Equal(Id(2), Second(first, [Track(2), Track(3, key: "10A")], 3));  // 0.088 below the best
        Assert.Equal(Id(2), Second(first, [Track(2), Track(3, key: "8B")]));      // nothing preferred
    }

    [Fact]
    public void A_preferred_track_never_adds_an_avoidable_key_clash() =>
        Assert.Equal(Id(2), Second(Track(1), [Track(2, key: "3A"), Track(3, key: "11A")], 3));

    [Fact]
    public void A_preferred_track_never_adds_an_avoidable_bpm_jump() =>
        Assert.Equal(Id(2), Second(Track(1), [Track(2, bpm: 134), Track(3, bpm: 134.5m)], 3));

    [Fact]
    public void A_preferred_track_is_at_most_one_energy_step_further_from_the_target() =>
        Assert.Equal(Id(2), Second(Track(1, energy: 7), [Track(2, energy: 5), Track(3, energy: 7)], 3));

    [Fact]
    public void Locked_tracks_stay_and_carry_no_rediscovery_label()
    {
        var first = Track(1);
        PlannedTrack[] locked = [new(1, first, true, 1, [])];
        var plan = new DjEngine().Generate([first, Track(2), Track(3, key: "8B")], Requirements(), Now, locked, History(1, 3));
        Assert.Equal(Id(1), plan.Tracks[0].Track.Id);
        Assert.Null(plan.Tracks[0].Rediscovery);
        Assert.DoesNotContain(plan.Tracks[0].Reasons, r => r.StartsWith("Rediscovery", StringComparison.Ordinal));
        Assert.Equal(RediscoveryCategory.NeverUsed, plan.Tracks[1].Rediscovery);
        Assert.Contains("Rediscovery: not in any saved set.", plan.Tracks[1].Reasons);
        Assert.Equal(1, plan.Rediscovery!.SelectedTracks);
        Assert.Equal(1, plan.Rediscovery.MatchingEligibleTracks);
    }

    [Fact]
    public void Unreadable_history_and_no_match_return_the_ordinary_tracks_and_say_why()
    {
        var engine = new DjEngine();
        TrackSnapshot[] library = [Track(1), Track(2), Track(3, key: "8B")];
        var ordinary = engine.Generate(library, Requirements(), Now);
        foreach (var (history, reason) in new[]
        {
            (new RediscoveryHistory(false, new Dictionary<Guid, RediscoveryCategory>()), RediscoveryReason.UnreadableHistory),
            (History(99), RediscoveryReason.NoMatchingTracks)
        })
        {
            var plan = engine.Generate(library, Requirements(), Now, null, history);
            Assert.Equal(JsonSerializer.Serialize(ordinary.Tracks), JsonSerializer.Serialize(plan.Tracks));
            Assert.Equal(RediscoveryStatus.NotApplied, plan.Rediscovery!.Status);
            Assert.Equal(reason, plan.Rediscovery.Reason);
        }
    }

    private static SetPlan Plan(params TrackSnapshot[] tracks) => new(Requirements(tracks.Length * 300),
        tracks.Select((t, i) => new PlannedTrack(i + 1, t, false, 1, [])).ToArray(), []);

    [Fact]
    public void A_large_health_loss_or_a_new_shortfall_drops_the_preference()
    {
        var ordinary = Plan(Track(1), Track(2), Track(3), Track(4));
        var clashing = Plan(Track(1), Track(5, key: "3B"), Track(6, key: "8A"), Track(7, key: "2B"));
        var protectedPlan = RediscoveryRules.Choose(ordinary, clashing, History(5).Matches, 1);
        Assert.Equal(RediscoveryReason.HealthProtection, protectedPlan.Rediscovery!.Reason);
        Assert.Equal(ordinary.Tracks, protectedPlan.Tracks);
        Assert.Equal(protectedPlan.Rediscovery.OrdinaryHealthScore, protectedPlan.Rediscovery.HealthScore);

        var slightly = Plan(Track(1), Track(5, key: "8B"), Track(3), Track(4));
        Assert.Equal(RediscoveryStatus.Applied, RediscoveryRules.Choose(ordinary, slightly, History(5).Matches, 1).Rediscovery!.Status);

        var shorter = slightly with { Tracks = slightly.Tracks.Take(2).ToArray() };
        Assert.Equal(RediscoveryReason.ConstraintsPreventIt, RediscoveryRules.Choose(ordinary, shorter, History(5).Matches, 1).Rediscovery!.Reason);
    }

    private static LibraryUsage Usage(params (int Track, int ImportedDaysAgo, int[] SetsDaysAgo)[] tracks)
    {
        var builder = new LibraryUsageBuilder(new InsightParameters(InsightScope.Eligible, Now, null, null, 90, 30),
            tracks.Select(t => new InsightTrack(Id(t.Track), "A", "T", "", "", "", Now.AddDays(-t.ImportedDaysAgo))).ToArray());
        var sets = tracks.SelectMany(t => t.SetsDaysAgo.Select((days, i) => (t.Track, Days: days, Index: i))).ToArray();
        foreach (var (track, days, index) in sets)
            builder.AddSet(new CountedSet(Id(track * 100 + index), null, 1, Now.AddDays(-days), JsonSerializer.Serialize(Plan(Track(track)))));
        return builder.Build();
    }

    [Fact]
    public void Categories_follow_the_definitions_and_boundaries()
    {
        var usage = Usage((1, 30, []), (2, 31, []), (3, 200, [90]), (4, 200, [91]), (5, 200, [10]), (6, 200, [10, 20]), (7, 200, [120, 130]));
        var matches = RediscoveryRules.Classify(usage, All).Matches;
        Assert.Equal(RediscoveryCategory.RecentlyImported, matches[Id(1)]);
        Assert.Equal(RediscoveryCategory.NeverUsed, matches[Id(2)]);
        Assert.Equal(RediscoveryCategory.Underused, matches[Id(3)]);   // exactly 90 days is not yet forgotten
        Assert.Equal(RediscoveryCategory.Forgotten, matches[Id(4)]);
        Assert.Equal(RediscoveryCategory.Underused, matches[Id(5)]);
        Assert.False(matches.ContainsKey(Id(6)));                      // active, two sets
        Assert.Equal(RediscoveryCategory.Forgotten, matches[Id(7)]);
        Assert.Equal(RediscoveryCategory.NeverUsed, RediscoveryRules.Classify(usage, [RediscoveryCategory.NeverUsed]).Matches[Id(1)]);
        Assert.Equal([Id(1)], RediscoveryRules.Classify(usage, [RediscoveryCategory.RecentlyImported]).Matches.Keys);
    }

    [Fact]
    public void Every_draft_is_protected_against_its_own_ordinary_equivalent()
    {
        var engine = new DjEngine();
        int applied = 0, kept = 0;
        for (int seed = 1; seed <= 40; seed++)
        {
            var random = new Random(seed);
            var library = Enumerable.Range(1, 60).Select(n => Track(n, 118 + random.Next(0, 160) / 10m, $"{random.Next(1, 13)}{(random.Next(2) == 0 ? 'A' : 'B')}",
                random.Next(2, 10), seconds: random.Next(240, 420))).ToArray();
            var history = History(Enumerable.Range(1, 60).Where(_ => random.Next(4) == 0).ToArray());
            var requirements = Requirements(2400, [new(0, 3), new(1, 8)]);
            var ordinary = engine.GenerateJourneys(library, requirements, Now);
            var drafts = engine.GenerateJourneys(library, requirements, Now, history);
            Assert.Equal(new[] { "best", "opening", "path" }, drafts.Select(d => d.Variant));
            Assert.Equal(JsonSerializer.Serialize(drafts.Select(d => d.Plan.Tracks)),
                JsonSerializer.Serialize(engine.GenerateJourneys(library.Reverse(), requirements, Now, history).Select(d => d.Plan.Tracks)));
            for (int i = 0; i < 3; i++)
            {
                var outcome = drafts[i].Plan.Rediscovery!;
                if (outcome.Status == RediscoveryStatus.Applied) applied++; else kept++;
                Assert.True(outcome.OrdinaryHealthScore - outcome.HealthScore <= RediscoveryRules.MaximumHealthDrop);
                var saved = engine.GenerateVariant(library, requirements, Now, drafts[i].Variant, history);
                Assert.Equal(drafts[i].Plan.Tracks.Select(t => t.Track.Id), saved.Tracks.Select(t => t.Track.Id));
                if (i == 0 && outcome.Status == RediscoveryStatus.NotApplied)
                    Assert.Equal(ordinary[0].Plan.Tracks.Select(t => t.Track.Id), drafts[0].Plan.Tracks.Select(t => t.Track.Id));
            }
        }
        Assert.True(applied > 90, $"applied {applied}, ordinary {kept}");
    }

    // F1 (review of MP-REDISC-001): the opening and path drafts used to be compared with an ordinary draft built from the
    // ORDINARY best journey while the preferential draft was built around the SHOWN best journey. This test builds each
    // draft's ordinary equivalent itself (same requirements, clock, forbidden opener or penalised tracks, no preference)
    // and requires the recorded baseline, the fallback and the 10-point limit to refer to exactly that draft.
    // Seeds 51 (opening, path) and 81 (opening) are the three cases the reviewer measured at 12 and 15 points.
    private static TrackSnapshot Mixed(int n, decimal bpm, string? key, int energy, int seconds, string genre) =>
        new(Id(n), $"A{n % 9}", $"T{n}", "", seconds, bpm, key, energy, genre, "", false, SourceKind.MyLibrary, null, new RightsProfile { CanReference = true });

    [Fact]
    public void A_library_with_one_possible_opener_gives_the_same_plan_and_outcome_in_every_draft()
    {
        var drafts = new DjEngine().GenerateJourneys([Track(1)], Requirements(300), Now, History(1));
        Assert.Equal(3, drafts.Count);
        Assert.All(drafts, d => Assert.Equal(drafts[0].Plan.Tracks.Select(t => t.Track.Id), d.Plan.Tracks.Select(t => t.Track.Id)));
        Assert.All(drafts, d => Assert.Equal(drafts[0].Plan.Rediscovery!.Status, d.Plan.Rediscovery!.Status));
    }

    private static int Health(SetPlan plan) => SetHealth.Evaluate(plan).Score!.Value;

    [Fact]
    public void Every_draft_is_compared_with_the_ordinary_draft_built_in_exactly_the_same_way()
    {
        var engine = new DjEngine();
        int compared = 0, applied = 0, fellBack = 0;
        for (int seed = 1; seed <= 150; seed++)
        {
            var random = new Random(seed);
            int size = new[] { 6, 9, 14, 30, 120, 400 }[seed % 6];
            var generator = new Random(seed);
            var library = Enumerable.Range(1, size).Select(n => Mixed(n, 118 + generator.Next(0, 200) / 10m,
                generator.Next(12) == 0 ? null : $"{generator.Next(1, 13)}{(generator.Next(2) == 0 ? 'A' : 'B')}", generator.Next(2, 10),
                generator.Next(200, 480), generator.Next(3) == 0 ? "Techno" : "House")).ToArray();
            EnergyPoint[]? targets = seed % 3 == 0 ? [new(0, 2), new(0.4, 8), new(1, 3)] : null;
            var requirements = new SetRequirements(new[] { 1500, 2700, 3600 }[seed % 3], 100, 150, seed % 4 == 0 ? "House" : null, null, null,
                (EnergyCurve)(seed % 5), SetMode.Planning, "HU", [])
            { EnergyTargets = targets, Rediscovery = new([RediscoveryCategory.NeverUsed], InsightScope.Eligible, 90, 30) };
            var history = History(Enumerable.Range(1, size).Where(_ => random.Next(4) == 0).ToArray());
            var drafts = engine.GenerateJourneys(library, requirements, Now, history);
            var shown = drafts[0].Plan;
            for (int i = 0; i < 3; i++)
            {
                var plan = drafts[i].Plan; var outcome = plan.Rediscovery!;
                // the ordinary equivalent of this draft, built here without the engine's helper
                var equivalent = i switch
                {
                    0 => engine.Generate(library, requirements, Now, null),
                    1 => engine.Generate(library, requirements, Now, null, new GenerationOptions { ForbiddenOpeningTrackId = shown.Tracks[0].Track.Id }),
                    _ => engine.Generate(library, requirements, Now, null, new GenerationOptions { PenalizedTrackIds = shown.Tracks.Select(t => t.Track.Id).ToHashSet() })
                };
                if (i > 0 && ReferenceEquals(plan, shown)) continue;   // a library with no second opener keeps the shown best
                if (i == 1) Assert.NotEqual(shown.Tracks[0].Track.Id, plan.Tracks[0].Track.Id);   // the opening draft opens differently from the shown best
                if (i > 0 && outcome.Status == RediscoveryStatus.Applied)
                {   // the preferential draft is built around the shown best, with the same options as its ordinary equivalent
                    var matching = library.Where(t => history.Matches.ContainsKey(t.Id) && DjEngine.IsEligible(t, requirements, Now)).Select(t => t.Id).ToHashSet();
                    var options = i == 1 ? new GenerationOptions { ForbiddenOpeningTrackId = shown.Tracks[0].Track.Id }
                        : new GenerationOptions { PenalizedTrackIds = shown.Tracks.Select(t => t.Track.Id).ToHashSet() };
                    Assert.Equal(engine.Generate(library, requirements, Now, null, options with { Preferred = matching }).Tracks.Select(t => t.Track.Id), plan.Tracks.Select(t => t.Track.Id));
                }
                compared++;
                Assert.Equal(Health(equivalent), outcome.OrdinaryHealthScore);
                if (outcome.Status == RediscoveryStatus.Applied)
                {
                    applied++;
                    Assert.True(Health(equivalent) - Health(plan) <= RediscoveryRules.MaximumHealthDrop, $"seed {seed} draft {i}: {Health(equivalent)} -> {Health(plan)}");
                }
                else
                {
                    fellBack++;
                    Assert.Equal(equivalent.Tracks.Select(t => t.Track.Id), plan.Tracks.Select(t => t.Track.Id));
                }
            }
        }
        Assert.True(compared > 400 && applied > 100 && fellBack > 0, $"compared {compared}, applied {applied}, fell back {fellBack}");
    }
}
