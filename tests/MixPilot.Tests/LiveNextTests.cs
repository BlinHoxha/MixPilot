using System.Diagnostics;
using System.Globalization;
using MixPilot.Domain;
using Xunit.Abstractions;

namespace MixPilot.Tests;

public sealed class LiveNextTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static TrackSnapshot Track(int id, int energy = 5) => new(new Guid(id, 0, 0, new byte[8]),
        "Artist", $"Track {id}", "Mix", 300, 124, "8A", energy, "House", "", null,
        SourceKind.MyLibrary, null, new() { CanReference = true });
    private static LiveNextRanking Rank(TrackSnapshot current, TrackSnapshot[] library, string direction = "hold") =>
        new DjEngine().RankNextTracks(current, library, new("HU", [], direction), Now);

    [Fact]
    public void Hand_computed_scores_change_order_with_direction_and_tie_by_id()
    {
        var current = Track(1);
        var down = Track(2, 4);
        var up = Track(3, 6);
        var hold = Rank(current, [up, down]);
        Assert.Equal(new[] { down.Id, up.Id }, hold.Items.Select(t => t.Track.Id));
        // Both transitions: .4 + .3 + .2*(8/9) + .1 = .977777...
        // Hold score: .7*.977777... + .3*(8/9) = .951111...
        Assert.All(hold.Items, t => { Assert.Equal(0.978, t.Transition); Assert.Equal(0.951, t.Score); });
        var rising = Rank(current, [down, up], "up");
        Assert.Equal(up.Id, Assert.Single(rising.Items).Track.Id);
        Assert.Equal(1, rising.Items[0].Score);
        Assert.False(rising.DirectionFallback);
        var falling = Rank(current, [up, down], "down");
        Assert.Equal(down.Id, Assert.Single(falling.Items).Track.Id);
        Assert.Equal(1, falling.Items[0].Score);
        Assert.False(falling.DirectionFallback);
    }

    [Theory]
    [InlineData(1, "down")]
    [InlineData(10, "up")]
    public void Energy_targets_clamp_to_the_scale(int energy, string direction)
    {
        var result = Rank(Track(1, energy), [Track(2, energy)], direction);
        Assert.Equal(1, Assert.Single(result.Items).Score);
        Assert.True(result.DirectionFallback);
    }

    [Fact]
    public void Bpm_window_is_inclusive_and_ignored_for_unknown_current_bpm()
    {
        var library = new[] { Track(2) with { Bpm = 118 }, Track(3) with { Bpm = 130 },
            Track(4) with { Bpm = 130.01m }, Track(5) with { Bpm = null } };
        Assert.Equal(new[] { Track(2).Id, Track(3).Id }, Rank(Track(1), library).Items.Select(t => t.Track.Id));
        Assert.Equal(3, Rank(Track(1) with { Bpm = null }, library).EligibleCount);
        var exact = new DjEngine().RankNextTracks(Track(1), [Track(2), library[0]], new("HU", [], BpmWindow: 0), Now);
        Assert.Equal(Track(2).Id, Assert.Single(exact.Items).Track.Id);
    }

    [Fact]
    public void Eligibility_reuses_planning_metadata_rights_genre_and_exclusions_without_duration_budget()
    {
        var current = Track(1);
        var library = new[]
        {
            current, Track(2), Track(3) with { Bpm = null }, Track(4) with { Energy = null },
            Track(5) with { Energy = 0 }, Track(6) with { Energy = 11 }, Track(7) with { DurationSeconds = 0 },
            Track(8) with { Rights = new() },
            Track(9) with { Rights = new() { CanReference = true, Territories = ["US"] } },
            Track(10) with { Rights = new() { CanReference = true, LicenseStart = Now.AddSeconds(1) } },
            Track(11) with { Rights = new() { CanReference = true, LicenseEnd = Now } },
            Track(12) with { Genre = "Techno" },
            Track(13) with { DurationSeconds = 7200, Mood = "Any", HasVocals = true,
                Rights = new() { CanReference = true, CanMix = false, Territories = ["hu"], LicenseStart = Now } },
            Track(14) with { MusicalKey = null, Rights = new() { CanReference = true, LicenseEnd = Now.AddSeconds(1) } }
        };
        var result = new DjEngine().RankNextTracks(current, library, new("HU", [Track(2).Id], Genre: "HOUSE"), Now);
        Assert.Equal(2, result.EligibleCount);
        Assert.Equal(new[] { Track(13).Id, Track(14).Id }, result.Items.Select(t => t.Track.Id));
        Assert.Empty(Rank(current, []).Items);
    }

    [Fact]
    public void Reasons_are_signed_invariant_ordered_and_use_the_shared_key_reason()
    {
        var prior = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("hu-HU");
            var current = Track(1);
            var result = Rank(current, [Track(2) with { Bpm = 125.25m, MusicalKey = "10A" }]);
            var item = Assert.Single(result.Items);
            Assert.Equal(new[] { "BPM +1.25", "Workable Camelot key change.", "Energy 5 → 5" }, item.Reasons);
            Assert.Equal(item.KeyReason, item.Reasons[1]);
            Assert.Equal("BPM -1.25", Assert.Single(Rank(current, [Track(2) with { Bpm = 122.75m }]).Items).Reasons[0]);
            Assert.Equal("BPM ±0", Assert.Single(Rank(current, [Track(2)]).Items).Reasons[0]);
            Assert.Equal("Key compatibility is limited or unknown.",
                Assert.Single(Rank(current, [Track(2) with { MusicalKey = null }]).Items).KeyReason);
        }
        finally { CultureInfo.CurrentCulture = prior; }
    }

    [Fact]
    public void Unknown_current_metadata_keeps_candidates_and_uses_full_energy_fit()
    {
        var current = Track(1) with { Bpm = null, Energy = null, MusicalKey = null };
        var result = Rank(current, [Track(3, 10), Track(2, 1)], "up");
        Assert.Equal(new[] { Track(2).Id, Track(3).Id }, result.Items.Select(t => t.Track.Id));
        Assert.All(result.Items, t =>
        {
            Assert.Equal(0.1, t.Transition);
            Assert.Equal(0.37, t.Score); // .7*.1 + .3*1
            Assert.Equal(new[] { "BPM unknown", "Key compatibility is limited or unknown.", "Energy unknown" }, t.Reasons);
        });
    }

    [Fact]
    public void Five_thousand_tracks_rank_within_a_generous_performance_bound()
    {
        var current = Track(1);
        var library = Enumerable.Range(1, 5000).Select(i => Track(i, 1 + i % 10)).ToArray();
        var request = new LiveNextOptions("HU", library.Skip(1).Take(500).Select(t => t.Id).ToArray(), Limit: 10);
        var engine = new DjEngine();
        engine.RankNextTracks(current, [Track(2)], request, Now); // Warm the code before measuring.
        var watch = Stopwatch.StartNew();
        var result = engine.RankNextTracks(current, library, request, Now);
        watch.Stop();
        output.WriteLine($"5,000 tracks, 500 played IDs: {watch.Elapsed.TotalMilliseconds:F3} ms");
        Assert.Equal(4499, result.EligibleCount);
        Assert.Equal(10, result.Items.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"Ranking took {watch.Elapsed.TotalMilliseconds:F3} ms");
    }
}
