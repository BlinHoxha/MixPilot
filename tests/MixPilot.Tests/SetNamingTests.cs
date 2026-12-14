using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class SetNamingTests
{
    private static SetRequirements Requirements(string? genre = null, string? mood = null,
        EnergyCurve curve = EnergyCurve.Wave, int seconds = 2700) =>
        new(seconds, 110, 140, genre, mood, null, curve, SetMode.Planning, "HU", []);
    private static Track Track(string genre = "", string subgenre = "") => new() { Genre = genre, Subgenre = subgenre };

    [Fact]
    public void Style_precedence_includes_exact_half_and_ignores_missing_metadata()
    {
        Assert.Equal("Progressive House - Wave - 45 min", SetNaming.Build(Requirements("House"),
            [Track("House", "Progressive House"), Track("House")]));
        Assert.Equal("Requested - Wave - 45 min", SetNaming.Build(Requirements("Requested"),
            [Track("House", "Deep"), Track("House"), Track("House")]));
        Assert.Equal("House - Wave - 45 min", SetNaming.Build(Requirements(),
            [Track("House"), Track(), Track("Techno"), Track("House")]));
        Assert.Equal("Mixed - Wave - 45 min", SetNaming.Build(Requirements(),
            [Track("House", "Deep"), Track("Techno", "Hard"), Track()]));
        Assert.Equal("Mixed - Wave - 45 min", SetNaming.Build(Requirements(), []));
    }

    [Fact]
    public void Style_counts_case_insensitively_and_breaks_ties_ordinally_with_stable_casing()
    {
        Track[] tracks = [Track("Zebra", "zebra"), Track("alpha", "alpha"),
            Track("ZEBRA", "Zebra"), Track("Alpha", "Alpha")];
        Assert.Equal("Alpha - Wave - 45 min", SetNaming.Build(Requirements("Requested"), tracks));
        Assert.Equal(SetNaming.Build(Requirements(), tracks), SetNaming.Build(Requirements(), tracks.Reverse()));
        foreach (var t in tracks) t.Subgenre = "";
        Assert.Equal("Alpha - Wave - 45 min", SetNaming.Build(Requirements(), tracks));
        Assert.Equal("ZEBRA - Wave - 45 min", SetNaming.Build(Requirements(),
            [Track("alpha"), Track("Zebra"), Track("ZEBRA")]));
    }

    [Theory]
    [InlineData(EnergyCurve.GradualBuild, "Progressive build")]
    [InlineData(EnergyCurve.Wave, "Wave")]
    [InlineData(EnergyCurve.PeakAndCooldown, "Peak & cooldown")]
    [InlineData(EnergyCurve.HighEnergy, "High energy")]
    [InlineData(EnergyCurve.WarmUp, "Warm-up")]
    public void Preset_shapes_mood_and_whole_requested_minutes(EnergyCurve curve, string label) =>
        Assert.Equal($"Dark Techno - {label} - 90 min", SetNaming.Build(
            Requirements(" Techno ", " Dark ", curve, 5459), [Track()]));

    [Fact]
    public void Profile_precedes_points_then_preset_and_unusable_parts_are_omitted()
    {
        var custom = Requirements() with { EnergyTargets = [new(0, 2), new(1, 8)] };
        Assert.Equal("Mixed - Sunset Terrace - 45 min", SetNaming.Build(custom, [], " Sunset Terrace "));
        Assert.Equal("Mixed - Custom journey - 45 min", SetNaming.Build(custom, []));
        Assert.Equal("Mixed - Custom journey - 45 min", SetNaming.Build(custom, [], "\0\t"));
        Assert.Equal("Techno - 45 min", SetNaming.Build(Requirements("Techno", curve: (EnergyCurve)99), []));
        Assert.Equal("MixPilot set - 0 min", SetNaming.Build(null, null));
    }

    [Fact]
    public void Parts_are_cleaned_suffixes_are_exact_and_every_candidate_fits_150()
    {
        Assert.Equal("Dark Techno - Sunset - 45 min", SetNaming.Build(Requirements(" \tTech\0no ", "Dark\r\n"),
            [], " Sun\nset "));
        string original = SetNaming.Build(Requirements("House"), []);
        Assert.Equal(original, SetNaming.Build(Requirements("House"), [], existingNames: [original.ToLowerInvariant()]));
        Assert.Equal(original + " (3)", SetNaming.Build(Requirements("House"), [],
            existingNames: [original, original + " (2)"]));
        var names = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            string name = SetNaming.Build(Requirements(new string('G', 100), new string('M', 100)), [],
                new string('P', 100), names);
            Assert.InRange(name.Length, 1, 150);
            Assert.DoesNotContain(name, names);
            Assert.Contains(" - 45 min", name);
            names.Add(name);
        }
        Assert.EndsWith(" (12)", names[^1]);
    }

    [Fact]
    public void Unusable_enumeration_never_throws_and_uses_generic_fallback()
    {
        static IEnumerable<Track> Broken()
        {
            yield return Track();
            throw new InvalidOperationException("Unavailable metadata");
        }
        Assert.Equal("MixPilot set - 60 min", SetNaming.Build(Requirements(seconds: 3600), Broken()));
        Assert.Equal("MixPilot set - 45 min", SetNaming.Build(Requirements(), [null!]));
    }
}
