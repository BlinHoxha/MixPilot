using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class EligibilityTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static SetRequirements Requirements => new(900, 120, 130, "House", "Deep", false,
        EnergyCurve.GradualBuild, SetMode.Planning, "HU", []);
    private static TrackSnapshot Track(int id) => new(new Guid(id, 0, 0, new byte[8]), "DJ", $"Track {id}",
        "", 300, 124, "8A", 5, "House", "Deep", false, SourceKind.MyLibrary, null, new() { CanReference = true });

    [Fact]
    public void Counts_are_cumulative_in_the_documented_order_and_name_the_first_blocker()
    {
        var library = new[]
        {
            Track(1) with { Bpm = null }, Track(2) with { Rights = new() }, Track(3) with { Bpm = 140 },
            Track(4) with { Genre = "Techno" }, Track(5) with { Mood = "Late" },
            Track(6) with { HasVocals = null }, Track(7), Track(8)
        };
        var r = Requirements with { ExcludedTrackIds = [Track(7).Id] };
        var result = DjEngine.DiagnoseEligibility(library, r, Now);
        Assert.Equal(8, result.LibraryCount);
        Assert.Equal(new[] { "metadata", "rights", "bpm", "genre", "mood", "vocals", "exclusions" }, result.Steps.Select(s => s.Filter));
        Assert.Equal(new[] { 7, 6, 5, 4, 3, 2, 1 }, result.Steps.Select(s => s.RemainingCount));
        Assert.Equal(1, result.EligibleCount);
        Assert.Null(result.BlockingFilter);

        var blocked = DjEngine.DiagnoseEligibility(library, r with { Mood = "Unknown" }, Now);
        Assert.Equal("mood", blocked.BlockingFilter);
        Assert.Equal(new[] { 7, 6, 5, 4, 0, 0, 0 }, blocked.Steps.Select(s => s.RemainingCount));
        var error = Assert.Throws<RuleViolation>(() => new DjEngine().Generate(library, r with { Mood = "Unknown" }, Now));
        Assert.Equal("no_eligible_tracks", error.Code);
        Assert.Contains("Mood 'Unknown' (4 before)", error.Message);
    }

    [Fact]
    public void Unset_optional_steps_are_omitted_and_empty_libraries_block_at_metadata()
    {
        var r = Requirements with { Genre = " ", Mood = null, HasVocals = null };
        var result = DjEngine.DiagnoseEligibility([Track(1)], r, Now);
        Assert.Equal(new[] { "metadata", "rights", "bpm" }, result.Steps.Select(s => s.Filter));
        Assert.Equal(1, result.EligibleCount);
        var empty = DjEngine.DiagnoseEligibility([], r, Now);
        Assert.Equal("metadata", empty.BlockingFilter);
        Assert.All(empty.Steps, s => Assert.Equal(0, s.RemainingCount));
    }

    [Fact]
    public void Diagnostics_equal_the_existing_eligibility_rules_across_metadata_rights_and_optional_filters()
    {
        var library = new[]
        {
            Track(1), Track(2) with { Bpm = null }, Track(3) with { Energy = null },
            Track(4) with { Energy = 0 }, Track(5) with { Energy = 11 }, Track(6) with { DurationSeconds = 0 },
            Track(7) with { Bpm = 120 }, Track(8) with { Bpm = 130 }, Track(9) with { Bpm = 131 },
            Track(10) with { Genre = "techno", Mood = "Late", HasVocals = true }, Track(11) with { HasVocals = null },
            Track(12) with { Rights = new() },
            Track(13) with { Rights = new() { CanReference = true, CanMix = true, Territories = ["hu"] } },
            Track(14) with { Rights = new() { CanReference = true, Territories = ["US"] } },
            Track(15) with { Rights = new() { CanReference = true, LicenseStart = Now } },
            Track(16) with { Rights = new() { CanReference = true, LicenseStart = Now.AddSeconds(1) } },
            Track(17) with { Rights = new() { CanReference = true, LicenseEnd = Now } },
            Track(18) with { Rights = new() { CanReference = true, LicenseEnd = Now.AddSeconds(1) } }
        };
        foreach (var genre in new[] { null, "HOUSE", "Techno", "Missing" })
        foreach (var mood in new[] { null, "deep", "Late" })
        foreach (var vocals in new bool?[] { null, true, false })
        foreach (var mode in Enum.GetValues<SetMode>())
        foreach (var territory in new[] { "HU", "US" })
        {
            var r = Requirements with { Genre = genre, Mood = mood, HasVocals = vocals, Mode = mode,
                Territory = territory, ExcludedTrackIds = [Track(1).Id] };
            bool Original(TrackSnapshot t) => t.Rights.Allows(r.Mode, r.Territory, Now) &&
                t.Bpm >= r.MinBpm && t.Bpm <= r.MaxBpm && t.Energy is >= 1 and <= 10 && t.DurationSeconds > 0 &&
                !r.ExcludedTrackIds.Contains(t.Id) && (string.IsNullOrWhiteSpace(r.Genre) || string.Equals(t.Genre, r.Genre, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrWhiteSpace(r.Mood) || string.Equals(t.Mood, r.Mood, StringComparison.OrdinalIgnoreCase)) &&
                (r.HasVocals is null || t.HasVocals == r.HasVocals);
            Assert.Equal(library.Count(Original), library.Count(t => DjEngine.IsEligible(t, r, Now)));
            Assert.Equal(library.Count(Original), DjEngine.DiagnoseEligibility(library, r, Now).EligibleCount);
        }
    }

    [Fact]
    public void Eligible_tracks_too_long_for_the_budget_do_not_claim_a_filter_blocked_them()
    {
        var r = Requirements with { DurationSeconds = 60 };
        var error = Assert.Throws<RuleViolation>(() => new DjEngine().Generate([Track(1)], r, Now));
        Assert.Equal("no_eligible_tracks", error.Code);
        Assert.Contains("duration budget", error.Message);
        Assert.Null(DjEngine.DiagnoseEligibility([Track(1)], r, Now).BlockingFilter);
    }
}
