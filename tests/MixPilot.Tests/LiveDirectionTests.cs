using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class LiveDirectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static TrackSnapshot Track(int id, int energy = 5) => new(new Guid(id, 0, 0, new byte[8]),
        "Artist", $"Track {id}", "Mix", 300, 124, "8A", energy, "House", "", null,
        SourceKind.MyLibrary, null, new() { CanReference = true });

    [Theory]
    [InlineData("uniform")]
    [InlineData("bell")]
    [InlineData("bimodal")]
    [InlineData("clustered")]
    public void Fixed_libraries_obey_direction_and_preserve_the_original_hold_ranking(string distribution)
    {
        int[] energies = distribution switch
        {
            "bell" => [1, 3, 4, 5, 5, 6, 6, 6, 6, 6, 7, 7, 8, 10],
            "bimodal" => [1, 2, 3, 3, 3, 4, 7, 8, 8, 8, 9, 10],
            "clustered" => [6, 7, 7, 7, 7, 7, 7, 8],
            _ => [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]
        };
        // Fixed arithmetic sequences: no runtime randomness, clock, or iteration-order dependency.
        var library = Enumerable.Range(1, 200).Select(i => Track(i, energies[(i - 1) % energies.Length]) with
        {
            Bpm = 122 + i % 5,
            MusicalKey = $"{1 + i % 12}{(i % 2 == 0 ? 'A' : 'B')}",
            Genre = i % 3 == 0 ? "Techno" : "House"
        }).ToArray();
        var engine = new DjEngine();
        foreach (var current in library)
        {
            var eligible = library.Where(t => t.Id != current.Id).ToArray();
            var hold = engine.RankNextTracks(current, library, new("HU", [], Limit: 10), Now);
            Assert.False(hold.DirectionFallback);
            Assert.Equal(199, hold.EligibleCount);
            AssertOriginalRanking(current, eligible, "hold", hold);
            foreach (string direction in new[] { "up", "down" })
            {
                var directional = eligible.Where(t => direction == "up"
                    ? t.Energy > current.Energy : t.Energy < current.Energy).ToArray();
                var result = engine.RankNextTracks(current, library, new("HU", [], direction, Limit: 10), Now);
                Assert.Equal(199, result.EligibleCount);
                Assert.Equal(directional.Length == 0, result.DirectionFallback);
                if (directional.Length == 0)
                    AssertOriginalRanking(current, eligible, direction, result);
                else
                {
                    Assert.Equal(Math.Min(10, directional.Length), result.Items.Count);
                    Assert.All(result.Items, item => Assert.True(direction == "up"
                        ? item.Track.Energy > current.Energy : item.Track.Energy < current.Energy));
                }
            }
        }
    }

    // MP-LIVE-001 formula, retained independently of RankNextTracks for hold/fallback regression checks.
    private static void AssertOriginalRanking(TrackSnapshot current, TrackSnapshot[] eligible,
        string direction, LiveNextRanking actual)
    {
        int delta = direction switch { "up" => 1, "down" => -1, _ => 0 };
        double? target = current.Energy is { } energy ? Math.Clamp(energy + delta, 1, 10) : null;
        var expected = eligible.Select(t =>
        {
            double bpm = current.Bpm is { } known ? Math.Max(0, 1 - (double)Math.Abs(t.Bpm!.Value - known) / 16) : 0;
            double energyFit = current.Energy is { } e ? 1 - Math.Abs(e - t.Energy!.Value) / 9.0 : 0;
            double transition = 0.4 * bpm + 0.3 * DjEngine.HarmonicScore(current.MusicalKey, t.MusicalKey) +
                0.2 * energyFit + 0.1 * (string.Equals(current.Genre, t.Genre, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            double fit = target is { } value ? 1 - Math.Abs(t.Energy!.Value - value) / 9 : 1;
            return (Track: t, Transition: transition, Score: 0.7 * transition + 0.3 * fit);
        }).OrderByDescending(t => t.Score).ThenBy(t => t.Track.Id).Take(10).ToArray();
        Assert.Equal(expected.Select(t => t.Track.Id), actual.Items.Select(t => t.Track.Id));
        for (int i = 0; i < expected.Length; i++)
        {
            var item = actual.Items[i];
            var track = expected[i].Track;
            Assert.Equal(Math.Round(expected[i].Score, 3), item.Score);
            Assert.Equal(Math.Round(expected[i].Transition, 3), item.Transition);
            double harmonic = DjEngine.HarmonicScore(current.MusicalKey, track.MusicalKey);
            string key = harmonic >= 0.8 ? "Compatible Camelot keys." : harmonic >= 0.45
                ? "Workable Camelot key change." : "Key compatibility is limited or unknown.";
            Assert.Equal(key, item.KeyReason);
            Assert.Equal(new[]
            {
                current.Bpm is { } bpm ? FormattableString.Invariant($"BPM {track.Bpm!.Value - bpm:+0.##;-0.##;±0}") : "BPM unknown",
                key, current.Energy is null ? "Energy unknown" : $"Energy {current.Energy} → {track.Energy}"
            }, item.Reasons);
        }
    }

    [Theory]
    [InlineData("up", 6, 8)]
    [InlineData("down", 4, 2)]
    public void Directional_scores_normalize_transition_without_energy_but_report_full_compatibility(
        string direction, int nearEnergy, int farEnergy)
    {
        var current = Track(1);
        var near = Track(3, nearEnergy) with { Bpm = 128, MusicalKey = "9A", Genre = "Techno" };
        var tie = near with { Id = Track(2).Id };
        var far = Track(4, farEnergy);
        var result = new DjEngine().RankNextTracks(current, [near, far, tie], new("HU", [], direction), Now);
        // Far: T'=(.4+.3+.1)/.8=1; fit=7/9; score=.7+.3*7/9=.933333...
        // Near: T'=(.4*.75+.3*.85)/.8=.69375; fit=1; score=.785625.
        Assert.Equal(new[] { far.Id, tie.Id, near.Id }, result.Items.Select(t => t.Track.Id));
        Assert.Equal(new[] { 0.933, 0.786, 0.786 }, result.Items.Select(t => t.Score));
        Assert.Equal(new[] { 0.933, 0.733, 0.733 }, result.Items.Select(t => t.Transition));
        Assert.False(result.DirectionFallback);
    }

    [Theory]
    [InlineData("up")]
    [InlineData("down")]
    public void Unknown_energy_uses_original_ranking_without_fallback(string direction)
    {
        foreach (decimal? bpm in new decimal?[] { 124, null })
        {
            var current = Track(1) with { Energy = null, Bpm = bpm };
            var library = new[] { Track(2, 1), Track(3, 5), Track(4, 10) with { Bpm = 126 } };
            var result = new DjEngine().RankNextTracks(current, library, new("HU", [], direction, Limit: 10), Now);
            Assert.False(result.DirectionFallback);
            AssertOriginalRanking(current, library, "hold", result);
        }
    }

    [Theory]
    [InlineData("up", 6)]
    [InlineData("down", 4)]
    public void Eligibility_precedes_direction_and_fallback(string direction, int energy)
    {
        var current = Track(1);
        var allowed = Track(2, energy);
        var blocked = new[]
        {
            Track(3, energy) with { Rights = new() },
            Track(4, energy) with { Rights = new() { CanReference = true, Territories = ["US"] } },
            Track(5, energy) with { Rights = new() { CanReference = true, LicenseStart = Now.AddSeconds(1) } },
            Track(6, energy) with { Rights = new() { CanReference = true, LicenseEnd = Now } },
            Track(7, energy) with { Bpm = 131 },
            Track(8, energy) with { Genre = "Techno" },
            Track(9, energy), // played
            Track(10, energy) with { DurationSeconds = 0 },
            Track(11, energy) with { Bpm = null },
            Track(12, energy) with { Energy = null }
        };
        var request = new LiveNextOptions("HU", [Track(9).Id], direction, Genre: "HOUSE");
        var engine = new DjEngine();
        var result = engine.RankNextTracks(current, [current, allowed, Track(13), .. blocked], request, Now);
        Assert.False(result.DirectionFallback);
        Assert.Equal(2, result.EligibleCount);
        Assert.Equal(allowed.Id, Assert.Single(result.Items).Track.Id);
        var fallback = engine.RankNextTracks(current, [current, Track(13), .. blocked], request, Now);
        Assert.True(fallback.DirectionFallback);
        Assert.Equal(1, fallback.EligibleCount);
        Assert.Equal(Track(13).Id, Assert.Single(fallback.Items).Track.Id);
        var empty = engine.RankNextTracks(current, [current, .. blocked], request, Now);
        Assert.True(empty.DirectionFallback);
        Assert.Equal(0, empty.EligibleCount);
        Assert.Empty(empty.Items);
    }

    [Fact]
    public void Directional_scoring_handles_unknown_current_bpm_and_key()
    {
        var current = Track(1) with { Bpm = null, MusicalKey = null };
        var result = new DjEngine().RankNextTracks(current, [Track(2, 7)], new("HU", [], "up"), Now);
        var item = Assert.Single(result.Items);
        Assert.False(result.DirectionFallback);
        Assert.Equal(0.354, item.Score); // .7*(.1/.8) + .3*(8/9) = .354166...
        Assert.Equal(0.256, item.Transition);
    }
}
