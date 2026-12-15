using System.Text.Json;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class LibraryInsightsTests
{
    private static readonly DateTimeOffset AsOf = InsightFixtures.AsOf;

    private static InsightTrack Track(string artist, string title, string genre = "House", string subgenre = "Deep House", double daysAgo = 400) =>
        new(Guid.NewGuid(), artist, title, "", genre, subgenre, AsOf.AddDays(-daysAgo));
    private static string Json(params InsightTrack[] tracks) => JsonSerializer.Serialize(new
    { Tracks = tracks.Select(t => new { Track = new { t.Id } }).ToArray() });
    private static CountedSet Set(DateTimeOffset at, string json, int? approved = null) => new(Guid.NewGuid(), approved, 1, at, json);
    private static InsightParameters Parameters(DateTimeOffset? from = null, DateTimeOffset? to = null, int forgotten = 90, int recent = 30,
        InsightScope scope = InsightScope.Eligible) => new(scope, AsOf, from, to, forgotten, recent);
    private static LibraryUsage Build(InsightParameters parameters, InsightTrack[] tracks, params CountedSet[] sets)
    {
        var builder = new LibraryUsageBuilder(parameters, tracks);
        foreach (var set in sets) builder.AddSet(set);
        return builder.Build();
    }
    private static Guid[] Ids(LibraryUsage usage, InsightTrackFilter filter) =>
        LibraryInsights.Select(usage, filter, null, null).Select(t => t.Track.Id).ToArray();
    private static TrackUsage Of(LibraryUsage usage, InsightTrack track) => usage.Tracks.Single(t => t.Track.Id == track.Id);

    [Fact]
    public void Plan_reader_reads_the_stored_plan_and_tolerates_older_shapes()
    {
        var a = InsightFixtures.NewTrack("A", "One"); var b = InsightFixtures.NewTrack("B", "Two");
        var stored = PlanTrackReader.Read(InsightFixtures.Plan(a, b));
        Assert.True(stored.Readable);
        Assert.Equal(new[] { a.Id, b.Id }, stored.TrackIds.ToArray());
        // Older or sparser shapes: no Origin, no snapshot fields, extra properties, any case, duplicated and empty track lists.
        string sparse = $$$"""{"tracks":[{"track":{"id":"{{{a.Id}}}","future":1}},{"Track":{"Id":"{{{a.Id}}}"}}],"extra":[1,2]}""";
        Assert.Equal(new[] { a.Id }, PlanTrackReader.Read(sparse).TrackIds.ToArray());
        var empty = PlanTrackReader.Read("""{"Tracks":[]}""");
        Assert.True(empty.Readable); Assert.Empty(empty.TrackIds);
    }

    [Theory]
    [InlineData(null, UnreadablePlanReason.InvalidJson)]
    [InlineData("", UnreadablePlanReason.InvalidJson)]
    [InlineData("{not json", UnreadablePlanReason.InvalidJson)]
    [InlineData("[1,2]", UnreadablePlanReason.MissingTracks)]
    [InlineData("""{"Warnings":[]}""", UnreadablePlanReason.MissingTracks)]
    [InlineData("""{"Tracks":"x"}""", UnreadablePlanReason.MissingTracks)]
    [InlineData("""{"Tracks":[{"Position":1}]}""", UnreadablePlanReason.InvalidTrackId)]
    [InlineData("""{"Tracks":[{"Track":{"Id":"not-a-guid"}}]}""", UnreadablePlanReason.InvalidTrackId)]
    [InlineData("""{"Tracks":[{"Track":{"Id":"00000000-0000-0000-0000-000000000000"}}]}""", UnreadablePlanReason.InvalidTrackId)]
    [InlineData("""{"Tracks":[{"Track":{"Id":12}}]}""", UnreadablePlanReason.InvalidTrackId)]
    public void Plan_reader_reports_unreadable_plans_and_never_returns_them_as_empty(string? json, UnreadablePlanReason reason)
    {
        var read = PlanTrackReader.Read(json);
        Assert.False(read.Readable);
        Assert.Equal(reason, read.Failure);
        Assert.Empty(read.TrackIds);
    }

    [Fact]
    public void Keys_trim_collapse_whitespace_and_ignore_case()
    {
        Assert.Equal("DEEP HOUSE", LibraryInsights.Key("  deep   house "));
        Assert.Equal("Deep House", LibraryInsights.Collapse("  Deep \t House "));
        Assert.Equal("", LibraryInsights.Key("   "));
        Assert.Equal("", LibraryInsights.Key(null));
    }

    [Fact]
    public void A_track_counts_once_per_set_however_often_it_repeats()
    {
        var a = Track("A", "One"); var b = Track("B", "Two");
        var usage = Build(Parameters(), [a, b], Set(AsOf.AddDays(-5), Json(a, a, b)), Set(AsOf.AddDays(-2), Json(a)));
        Assert.Equal(2, Of(usage, a).AllTimeSavedSetCount);
        Assert.Equal(1, Of(usage, b).AllTimeSavedSetCount);
        Assert.Equal(AsOf.AddDays(-2), Of(usage, a).LastSavedSetAt);
        Assert.Equal(2, usage.UsedTrackCount);
        Assert.Null(usage.UsedTrackCountInPeriod);
        Assert.All(usage.Tracks, t => Assert.Null(t.SelectedPeriodSavedSetCount));
        Assert.True(usage.IsAuthoritative);
    }

    [Fact]
    public void Forgotten_and_recent_import_boundaries_are_exact()
    {
        var edge = Track("A", "Edge"); var past = Track("A", "Past");
        var fresh = Track("A", "Fresh", daysAgo: 30); var old = Track("A", "Old", daysAgo: 30.000001);
        var usage = Build(Parameters(), [edge, past, fresh, old],
            Set(AsOf.AddDays(-90), Json(edge)), Set(AsOf.AddDays(-90).AddTicks(-1), Json(past)));
        Assert.Equal(TrackUsageStatus.Active, Of(usage, edge).Status);      // exactly forgottenDays ago: not yet forgotten
        Assert.Equal(TrackUsageStatus.Forgotten, Of(usage, past).Status);   // one tick older
        Assert.True(Of(usage, fresh).RecentlyImported);                      // exactly recentImportDays: inclusive
        Assert.False(Of(usage, old).RecentlyImported);
        Assert.Equal(TrackUsageStatus.NeverUsed, Of(usage, fresh).Status);
        Assert.Equal(1, usage.Count(TrackUsageStatus.NeverUsed, true));
        Assert.Equal(1, usage.Count(TrackUsageStatus.NeverUsed, false));
        Assert.Equal(usage.Tracks.Count, usage.Count(TrackUsageStatus.NeverUsed) + usage.Count(TrackUsageStatus.Forgotten) + usage.Count(TrackUsageStatus.Active));
    }

    [Fact]
    public void A_date_window_never_changes_a_classification_and_the_period_is_half_open()
    {
        var a = Track("A", "One"); var b = Track("B", "Two"); var c = Track("C", "Three");
        var from = AsOf.AddDays(-30); var to = AsOf.AddDays(-10);
        var sets = new[]
        {
            Set(AsOf.AddDays(-200), Json(a)),   // before the window
            Set(from, Json(b)),                 // exactly at from: inside
            Set(to, Json(c))                    // exactly at to: outside
        };
        var windowed = Build(Parameters(from, to), [a, b, c], sets);
        var open = Build(Parameters(), [a, b, c], sets);
        Assert.Equal(open.Tracks.Select(t => (t.Track.Id, t.Status)), windowed.Tracks.Select(t => (t.Track.Id, t.Status)));
        Assert.Equal(TrackUsageStatus.Forgotten, Of(windowed, a).Status);
        Assert.Equal(1, Of(windowed, a).AllTimeSavedSetCount);
        Assert.Equal(0, Of(windowed, a).SelectedPeriodSavedSetCount);
        Assert.Equal(1, Of(windowed, b).SelectedPeriodSavedSetCount);
        Assert.Equal(0, Of(windowed, c).SelectedPeriodSavedSetCount);
        Assert.Equal(1, windowed.Sets.SelectedPeriod);
        Assert.Equal(1, windowed.UsedTrackCountInPeriod);
        Assert.Equal(3, windowed.UsedTrackCount);
        // One-sided periods: only from is [from, +infinity), only to is (-infinity, to).
        Assert.Equal(2, Build(Parameters(from: from), [a, b, c], sets).Sets.SelectedPeriod);
        Assert.Equal(2, Build(Parameters(to: to), [a, b, c], sets).Sets.SelectedPeriod);
    }

    [Fact]
    public void Unresolved_references_are_distinct_across_repeats_and_sets_and_are_excluded_from_the_library()
    {
        var a = Track("A", "One"); var ghost = Track("G", "Deleted"); var ghost2 = Track("G", "Deleted too");
        var usage = Build(Parameters(), [a], Set(AsOf.AddDays(-5), Json(a, ghost, ghost)), Set(AsOf.AddDays(-4), Json(ghost, ghost2)));
        Assert.Equal(2, usage.UnresolvedTrackReferenceCount);
        Assert.Single(usage.Tracks);
        Assert.Equal(1, Of(usage, a).AllTimeSavedSetCount);
        Assert.Equal(1, usage.Artists.Ranked.Single().AllTime.Appearances);   // the deleted tracks add nothing to rankings
    }

    [Fact]
    public void Metadata_rankings_count_appearances_distinct_sets_and_distinct_tracks_with_deterministic_ties_and_spelling()
    {
        var a1 = Track("Artist  A", "One", "House", "Deep House");
        var a2 = Track("Artist A", "Two", "house", "Deep  House");
        var a3 = Track("artist a", "Three", "Techno", "Peak Time");
        var b = Track("Artist B", "Four", "Techno", "Peak Time");
        var z1 = Track("Zed", "Five", "Ambient", "Drone"); var z2 = Track("ZED", "Six", "Ambient", "Drone");
        var blank = Track("  ", "Seven", "", "");
        var usage = Build(Parameters(), [a1, a2, a3, b, z1, z2, blank],
            Set(AsOf.AddDays(-5), Json(a1, a2, b)), Set(AsOf.AddDays(-4), Json(a1, blank)),
            Set(AsOf.AddDays(-3), Json(a3)), Set(AsOf.AddDays(-2), Json(z1, z2)));
        // Artists: ARTIST A = a1 twice + a2 + a3 (4 appearances) in 3 sets over 3 tracks; ZED = 2 appearances, 1 set, 2 tracks.
        Assert.Equal(new[] { "Artist A", "ZED", "Artist B" }, usage.Artists.Ranked.Select(x => x.Value).ToArray());
        Assert.Equal(new MetricSet(4, 3, 3), usage.Artists.Ranked[0].AllTime);   // most frequent spelling "Artist A" (2) beats "artist a" (1)
        Assert.Equal(new MetricSet(2, 1, 2), usage.Artists.Ranked[1].AllTime);   // "Zed" and "ZED" tie: the ordinal-first spelling wins
        Assert.Equal(new MetricSet(1, 1, 1), usage.Artists.Ranked[2].AllTime);
        Assert.Equal(new MetricSet(1, 1, 1), usage.Artists.Unspecified.AllTime);
        Assert.Equal("Unspecified", usage.Artists.Unspecified.Value);
        // Genres: "House" and "house" are one key; ties on appearances fall to distinct sets (Techno 2 sets before Ambient 1 set).
        Assert.Equal(new[] { "House", "Techno", "Ambient" }, usage.Genres.Ranked.Select(x => x.Value).ToArray());
        Assert.Equal(new MetricSet(3, 2, 2), usage.Genres.Ranked[0].AllTime);
        Assert.Equal(new MetricSet(2, 2, 2), usage.Genres.Ranked[1].AllTime);
        Assert.Equal(new MetricSet(2, 1, 2), usage.Genres.Ranked[2].AllTime);
        Assert.Equal(new MetricSet(1, 1, 1), usage.Genres.Unspecified.AllTime);
        Assert.Equal(new MetricSet(1, 1, 1), usage.Subgenres.Unspecified.AllTime);
        Assert.Equal("Deep House", usage.Subgenres.Ranked.Single(x => x.AllTime.Appearances == 3).Value);   // "Deep  House" collapses
        Assert.All(usage.Artists.Ranked, x => Assert.Null(x.SelectedPeriod));
    }

    [Fact]
    public void Rankings_switch_to_the_selected_period_when_one_is_selected()
    {
        var a = Track("Artist A", "One"); var b = Track("Artist B", "Two");
        var from = AsOf.AddDays(-20);
        var usage = Build(Parameters(from), [a, b], Set(AsOf.AddDays(-100), Json(a)), Set(AsOf.AddDays(-99), Json(a)), Set(AsOf.AddDays(-10), Json(b)));
        Assert.True(usage.RankByPeriod);
        Assert.Equal(new[] { "Artist B" }, usage.Artists.Ranked.Select(x => x.Value).ToArray());   // only values with period appearances are ranked
        Assert.Equal(new MetricSet(1, 1, 1), usage.Artists.Ranked[0].SelectedPeriod);
        Assert.Equal(new MetricSet(1, 1, 1), usage.Artists.Ranked[0].AllTime);
    }

    [Fact]
    public void Unreadable_counted_plans_make_the_result_provisional_and_are_never_counted_as_empty_sets()
    {
        var a = Track("A", "One");
        var bad = new CountedSet(Guid.Parse("00000000-0000-0000-0000-0000000000bb"), null, 1, AsOf.AddDays(-3), "{broken");
        var missing = new CountedSet(Guid.Parse("00000000-0000-0000-0000-0000000000aa"), 9, null, null, null);
        var usage = Build(Parameters(), [a], Set(AsOf.AddDays(-5), Json(a)), bad, missing);
        Assert.False(usage.IsAuthoritative);
        Assert.False(usage.Integrity.Complete);
        Assert.Equal(2, usage.Integrity.UnreadableCountedVersionCount);
        Assert.Equal(new[] { missing.SetId, bad.SetId }, usage.Integrity.UnreadableSetIds.ToArray());   // ascending
        Assert.Equal(1, usage.Integrity.Reasons[UnreadablePlanReason.InvalidJson]);
        Assert.Equal(1, usage.Integrity.Reasons[UnreadablePlanReason.MissingCountedVersion]);
        Assert.Equal(3, usage.Sets.InScope);
        Assert.Equal(1, usage.Sets.Readable);
        Assert.Equal(1, usage.Sets.Approved);
        Assert.Equal(1, Of(usage, a).AllTimeSavedSetCount);
        // The listed set ids are capped and the cap is reported.
        var many = Enumerable.Range(1, 25).Select(i => new CountedSet(new Guid(i, 0, 0, new byte[8]), null, 1, AsOf, "x")).ToArray();
        var capped = Build(Parameters(), [a], many).Integrity;
        Assert.Equal(25, capped.UnreadableCountedVersionCount);
        Assert.Equal(InsightIntegrity.MaximumListedSets, capped.UnreadableSetIds.Count);
        Assert.True(capped.UnreadableSetIdsTruncated);
    }

    [Fact]
    public void Most_used_needs_two_sets_and_is_ordered_deterministically()
    {
        var a = Track("B Artist", "Same"); var b = Track("A Artist", "Same"); var c = Track("C", "Single"); var d = Track("D", "Triple");
        var usage = Build(Parameters(), [a, b, c, d],
            Set(AsOf.AddDays(-9), Json(a, b, c, d)), Set(AsOf.AddDays(-8), Json(a, b, d)), Set(AsOf.AddDays(-7), Json(d)));
        var ranked = LibraryInsights.MostUsed(usage);
        Assert.Equal(new[] { d.Id, b.Id, a.Id }, ranked.Select(t => t.Track.Id).ToArray());   // 3 sets; then 2 and 2 tied: artist key A before B
        Assert.DoesNotContain(ranked, t => t.Track.Id == c.Id);
        Assert.Equal(ranked.Select(t => t.Track.Id).ToArray(), LibraryInsights.MostUsed(usage).Select(t => t.Track.Id).ToArray());
    }

    [Fact]
    public void Track_selection_filters_by_status_and_orders_deterministically_with_nulls_first_for_ascending_dates()
    {
        var never1 = Track("Z", "Never", daysAgo: 10); var never2 = Track("Y", "Never", daysAgo: 100);
        var forgotten = Track("F", "Old"); var active = Track("A", "New");
        var usage = Build(Parameters(), [never1, never2, forgotten, active],
            Set(AsOf.AddDays(-200), Json(forgotten)), Set(AsOf.AddDays(-3), Json(active)));
        Assert.Equal(new[] { never1.Id, never2.Id }, Ids(usage, InsightTrackFilter.NeverUsed));
        Assert.Equal(new[] { never1.Id }, Ids(usage, InsightTrackFilter.RecentlyImportedNeverUsed));
        Assert.Equal(new[] { never2.Id }, Ids(usage, InsightTrackFilter.OlderNeverUsed));
        Assert.Equal(new[] { forgotten.Id }, Ids(usage, InsightTrackFilter.Forgotten));
        Assert.Equal(new[] { active.Id }, Ids(usage, InsightTrackFilter.Active));
        Assert.Equal(2, Ids(usage, InsightTrackFilter.Used).Length);
        var byLast = LibraryInsights.Select(usage, InsightTrackFilter.All, InsightTrackSortKey.LastSavedSetAt, false).Select(t => t.Track.Id).ToArray();
        Assert.Equal(new[] { never2.Id, never1.Id, forgotten.Id, active.Id }, byLast);   // nulls first, ties by artist key
        var byArtist = LibraryInsights.Select(usage, InsightTrackFilter.All, InsightTrackSortKey.Artist, null).Select(t => t.Track.ArtistKey).ToArray();
        Assert.Equal(new[] { "A", "F", "Y", "Z" }, byArtist);
    }
}
