using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MixPilot.Contracts;
using MixPilot.Domain;
using MixPilot.Infrastructure;
using static MixPilot.Tests.InsightFixtures;

namespace MixPilot.Tests;

public sealed class LibraryInsightsApiTests
{
    private const string Owner = "insights-owner";
    private const string Summary = "/api/v1/insights/library/summary";
    private const string TracksUrl = "/api/v1/insights/library/tracks";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static ApiFactory Factory() => new(services =>
    {
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(AsOf));
    });

    private static async Task<(HttpStatusCode Status, string Body)> Raw(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
    private static async Task<T> Get<T>(HttpClient client, string url)
    {
        var (status, body) = await Raw(client, url);
        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}");
        return JsonSerializer.Deserialize<CommonResult<T>>(body, Json)!.Data!;
    }
    private static Task<LibraryInsightsSummaryResponse> Sum(HttpClient client, string query = "") => Get<LibraryInsightsSummaryResponse>(client, Summary + query);
    private static Task<LibraryInsightTracksResponse> Tracks(HttpClient client, string query = "") => Get<LibraryInsightTracksResponse>(client, TracksUrl + query);
    private static async Task Seed(ApiFactory factory, string subject, IEnumerable<Track> tracks, params DjSet[] sets)
    {
        await using var db = factory.OwnerContext(subject);
        await InsightFixtures.Seed(db, tracks, sets);
    }
    private static async Task Change(ApiFactory factory, string subject, Func<MixPilotDbContext, Task> change)
    {
        await using var db = factory.OwnerContext(subject);
        await change(db);
        await db.SaveChangesAsync();
    }
    private static string Iso(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
    private static Dictionary<string, InsightTrackResponse> ByTitle(LibraryInsightTracksResponse response) => response.Tracks.Items!.ToDictionary(t => t.Title);

    [Fact]
    public async Task Capability_is_advertised_and_both_routes_need_no_data()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        Assert.Contains("libraryInsights", (await Get<CapabilitiesResponse>(client, "/api/v1/capabilities")).EnabledFeatures);
    }

    [Fact]
    public async Task Empty_library_returns_zeroes_a_complete_result_and_the_saved_set_basis()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        var summary = await Sum(client);
        Assert.Equal(AsOf, summary.AsOf); Assert.Equal("savedSets", summary.Basis); Assert.Equal(LibraryInsightScope.Eligible, summary.Scope);
        Assert.Equal(new InsightParametersResponse(90, 30, 5), summary.Parameters);
        Assert.Equal(new InsightPeriodResponse(false, null, null), summary.Period);
        Assert.Equal(0, summary.Library.TrackCount); Assert.Equal(0, summary.Library.AllTime.Utilization); Assert.Null(summary.Library.SelectedPeriod);
        Assert.Equal(new InsightClassificationResponse(0, 0, 0, 0, 0), summary.Classification);
        Assert.Equal(new InsightSetsResponse(0, 0, 0, 0, null), summary.Sets);
        Assert.Equal(0, summary.UnresolvedTrackReferenceCount);
        Assert.Equal(new InsightActivityCounts(0, 0, 0, 0), summary.Activity.AllTime); Assert.Null(summary.Activity.SelectedPeriod);
        Assert.Equal(new InsightRankingResponse(InsightRankingBasis.AllTime, 2), summary.Ranking);
        Assert.Empty(summary.MostUsedTracks); Assert.Empty(summary.TopArtists.Items); Assert.Empty(summary.TopGenres.Items); Assert.Empty(summary.TopSubgenres.Items);
        Assert.Equal(new InsightMetricSet(0, 0, 0), summary.TopArtists.Unspecified.AllTime);
        Assert.True(summary.Integrity.Complete); Assert.Empty(summary.Warnings); Assert.Empty(summary.Integrity.ProvisionalResults);
        var tracks = await Tracks(client);
        Assert.Equal(0, tracks.Tracks.TotalCount); Assert.Empty(tracks.Tracks.Items!);
    }

    [Fact]
    public async Task A_library_without_saved_sets_is_all_never_used_and_splits_recent_imports_from_older_ones()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        await Seed(factory, Owner, [NewTrack("A", "r1", importedDaysAgo: 10), NewTrack("B", "r2", importedDaysAgo: 30),
            NewTrack("C", "o1", importedDaysAgo: 31), NewTrack("D", "o2", importedDaysAgo: 100), NewTrack("E", "o3", importedDaysAgo: 365)]);
        var summary = await Sum(client);
        Assert.Equal(new InsightClassificationResponse(5, 2, 3, 0, 0), summary.Classification);
        Assert.Equal(0, summary.Library.AllTime.UsedTrackCount); Assert.Equal(0, summary.Library.AllTime.Utilization);
        Assert.Equal(new InsightSetsResponse(0, 0, 0, 0, null), summary.Sets);
        var recent = await Tracks(client, "?status=recentlyImportedNeverUsed");
        Assert.Equal(new[] { "r1", "r2" }, recent.Tracks.Items!.Select(t => t.Title).ToArray());     // newest import first
        Assert.All(recent.Tracks.Items!, t => { Assert.Equal(InsightTrackStatus.NeverUsed, t.Status); Assert.True(t.RecentlyImported); Assert.Null(t.LastSavedSetAt); });
        Assert.Equal(3, (await Tracks(client, "?status=olderNeverUsed")).Tracks.TotalCount);
    }

    [Fact]
    public async Task The_approved_version_is_counted_even_when_newer_drafts_exist_otherwise_the_latest_and_moves_with_approval()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        Track a = NewTrack("A", "a"), b = NewTrack("B", "b"), c = NewTrack("C", "c"), d = NewTrack("D", "d");
        DateTimeOffset t1 = AsOf.AddDays(-30), t2 = AsOf.AddDays(-20), t3 = AsOf.AddDays(-10);
        var set = NewSet("Counted", 2, Version(t1, a, b), Version(t2, a, b, c), Version(t3, d));
        await Seed(factory, Owner, [a, b, c, d], set);
        async Task<Dictionary<string, (int Count, DateTimeOffset? Last)>> Usage() =>
            ByTitle(await Tracks(client)).ToDictionary(p => p.Key, p => (p.Value.AllTimeSavedSetCount, p.Value.LastSavedSetAt));

        var approved = await Usage();                                   // approved version 2 wins over the newer draft 3
        Assert.Equal((1, t2), approved["a"]); Assert.Equal((1, t2), approved["c"]); Assert.Equal((0, null), approved["d"]);
        await Change(factory, Owner, async db => { var s = await db.Sets.Include(x => x.Versions).SingleAsync(); s.ApprovedVersion = null; s.Revision++; });
        var latest = await Usage();                                     // no approval: the latest version 3 counts
        Assert.Equal((0, null), latest["a"]); Assert.Equal((1, t3), latest["d"]);
        await Change(factory, Owner, async db => { var s = await db.Sets.SingleAsync(); s.ApprovedVersion = 1; s.Revision++; });
        var moved = await Usage();                                      // approval moved back to version 1
        Assert.Equal((1, t1), moved["a"]); Assert.Equal((0, null), moved["c"]); Assert.Equal((0, null), moved["d"]);
        var summary = await Sum(client);
        Assert.Equal(new InsightSetsResponse(1, 1, 1, 1, null), summary.Sets);
    }

    [Fact]
    public async Task Regeneration_edits_and_renames_do_not_inflate_usage()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        var a = NewTrack("A", "a"); var b = NewTrack("B", "b");
        var drafts = Enumerable.Range(0, 5).Select(i => Version(AsOf.AddDays(-20 + i), a)).ToArray();          // five versions, all with A
        var approvedWithDrafts = NewSet("Approved", 1, Version(AsOf.AddDays(-40), b), Version(AsOf.AddDays(-39), a), Version(AsOf.AddDays(-38), a));
        await Seed(factory, Owner, [a, b], NewSet("Drafts", null, drafts), approvedWithDrafts);
        var before = ByTitle(await Tracks(client));
        Assert.Equal(1, before["a"].AllTimeSavedSetCount);                  // five versions in one set count once; approved v1 has only B
        Assert.Equal(AsOf.AddDays(-16), before["a"].LastSavedSetAt);         // documented: an unapproved set's date is its latest version's
        Assert.Equal(1, before["b"].AllTimeSavedSetCount); Assert.Equal(AsOf.AddDays(-40), before["b"].LastSavedSetAt);
        await Change(factory, Owner, async db =>
        {
            foreach (var s in await db.Sets.ToListAsync()) { s.Name += " renamed"; s.Revision += 3; s.UpdatedAt = AsOf; }
        });
        var after = ByTitle(await Tracks(client));
        Assert.Equal(before.Select(p => (p.Key, p.Value.AllTimeSavedSetCount, p.Value.LastSavedSetAt)), after.Select(p => (p.Key, p.Value.AllTimeSavedSetCount, p.Value.LastSavedSetAt)));
        Assert.Equal(8, (await Sum(client)).Activity.AllTime.MusicalVersionsCreated);                         // renames add no musical versions
    }

    [Fact]
    public async Task Deleted_sets_and_deleted_tracks_leave_the_library_metrics_and_unresolved_references_are_distinct()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        Track x = NewTrack("X", "x"), y = NewTrack("Y", "y"), z = NewTrack("Z", "z");
        await Seed(factory, Owner, [x, y, z], NewSet("One", null, Version(AsOf.AddDays(-9), x, x, y)), NewSet("Two", null, Version(AsOf.AddDays(-8), x, y, z)));
        await Change(factory, Owner, async db => db.Tracks.Remove(await db.Tracks.SingleAsync(t => t.Title == "x")));
        var summary = await Sum(client);
        Assert.Equal(2, summary.Library.TrackCount);
        Assert.Equal(1, summary.UnresolvedTrackReferenceCount);          // x is repeated in one set and appears in two sets: counted once
        var usage = ByTitle(await Tracks(client));
        Assert.Equal(2, usage["y"].AllTimeSavedSetCount);
        Assert.Equal(1, usage["z"].AllTimeSavedSetCount);
        await Change(factory, Owner, async db => db.Sets.Remove(await db.Sets.SingleAsync(s => s.Name == "Two")));
        usage = ByTitle(await Tracks(client));
        Assert.Equal(1, usage["y"].AllTimeSavedSetCount);
        Assert.Equal(InsightTrackStatus.NeverUsed, usage["z"].Status);
        Assert.Equal(1, (await Sum(client)).UnresolvedTrackReferenceCount);
        await Change(factory, Owner, async db => db.Sets.Remove(await db.Sets.SingleAsync()));
        summary = await Sum(client);
        Assert.Equal(0, summary.UnresolvedTrackReferenceCount);
        Assert.Equal(new InsightSetsResponse(0, 0, 0, 0, null), summary.Sets);
        Assert.Equal(0, summary.Library.AllTime.UsedTrackCount);
    }

    [Fact]
    public async Task All_time_and_selected_period_results_are_separate_and_the_period_is_half_open_in_utc()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        Track a = NewTrack("A", "a"), b = NewTrack("B", "b"), c = NewTrack("C", "c");
        DateTimeOffset edge = AsOf.AddDays(-30);                                     // 2026-11-15T12:00:00Z
        await Seed(factory, Owner, [a, b, c], NewSet("Old", null, Version(AsOf.AddDays(-200), a)),
            NewSet("Edge", null, Version(edge, b)), NewSet("Recent", null, Version(AsOf.AddDays(-5), c)));
        var open = await Sum(client);
        var period = await Sum(client, $"?from={Iso(edge)}");
        Assert.Equal(new InsightPeriodResponse(true, edge, null), period.Period);
        Assert.Equal(2, period.Sets.SelectedPeriodSetCount); Assert.Equal(3, period.Sets.InScopeSetCount);   // from is inclusive
        Assert.Equal(3, period.Library.AllTime.UsedTrackCount); Assert.Equal(1.0, period.Library.AllTime.Utilization);
        Assert.Equal(2, period.Library.SelectedPeriod!.UsedTrackCount); Assert.Equal(2.0 / 3.0, period.Library.SelectedPeriod.Utilization, 12);
        Assert.Equal(open.Classification, period.Classification);                // the window never changes a classification
        Assert.Equal(new InsightClassificationResponse(0, 0, 0, 1, 2), period.Classification);
        Assert.Equal(InsightRankingBasis.SelectedPeriod, period.Ranking.Basis);
        Assert.Equal(2, period.Activity.SelectedPeriod!.SetsCreated); Assert.Equal(3, period.Activity.AllTime.SetsCreated);
        var upTo = await Sum(client, $"?to={Iso(edge)}");                          // to is exclusive: the set saved exactly at "to" is out
        Assert.Equal(new InsightPeriodResponse(true, null, edge), upTo.Period);
        Assert.Equal(1, upTo.Sets.SelectedPeriodSetCount);
        Assert.Equal(1, upTo.Library.SelectedPeriod!.UsedTrackCount);
        var offset = await Sum(client, "?from=2026-11-15T13:00:00%2B01:00");       // the same instant written with an offset
        Assert.Equal(edge, offset.Period.From); Assert.Equal(TimeSpan.Zero, offset.Period.From!.Value.Offset);
        Assert.Equal(2, offset.Sets.SelectedPeriodSetCount);
        var future = await Sum(client, $"?to={Iso(AsOf.AddDays(10))}");            // a future "to" is accepted and equals an open end
        Assert.Equal(3, future.Sets.SelectedPeriodSetCount);
        var rows = await Tracks(client, $"?from={Iso(edge)}&status=used&sortBy=selectedPeriodSavedSetCount");
        Assert.All(rows.Tracks.Items!, t => Assert.NotNull(t.SelectedPeriodSavedSetCount));
        Assert.Equal(0, ByTitle(await Tracks(client, $"?from={Iso(edge)}"))["a"].SelectedPeriodSavedSetCount);
        Assert.All((await Tracks(client)).Tracks.Items!, t => Assert.Null(t.SelectedPeriodSavedSetCount));
    }

    [Fact]
    public async Task Forgotten_and_recent_import_thresholds_follow_the_parameters_with_exact_boundaries()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        Track edge = NewTrack("A", "edge"), past = NewTrack("A", "past"), fresh = NewTrack("A", "fresh"), old = NewTrack("A", "old");
        fresh.CreatedAt = AsOf.AddDays(-30); old.CreatedAt = AsOf.AddDays(-30) - TimeSpan.FromSeconds(1);
        Track week = NewTrack("B", "week"), weekPast = NewTrack("B", "weekPast"), day = NewTrack("B", "day"), dayOld = NewTrack("B", "dayOld");
        day.CreatedAt = AsOf.AddDays(-1); dayOld.CreatedAt = AsOf.AddDays(-1) - TimeSpan.FromSeconds(1);
        await Seed(factory, Owner, [edge, past, fresh, old, week, weekPast, day, dayOld],
            NewSet("S1", null, Version(AsOf.AddDays(-90), edge)), NewSet("S2", null, Version(AsOf.AddDays(-90) - TimeSpan.FromSeconds(1), past)),
            NewSet("S3", null, Version(AsOf.AddDays(-7), week)), NewSet("S4", null, Version(AsOf.AddDays(-7) - TimeSpan.FromSeconds(1), weekPast)));
        var byDefault = ByTitle(await Tracks(client, "?pageSize=100"));
        Assert.Equal(InsightTrackStatus.Active, byDefault["edge"].Status);        // exactly 90 days: not yet forgotten
        Assert.Equal(InsightTrackStatus.Forgotten, byDefault["past"].Status);     // one second older
        Assert.True(byDefault["fresh"].RecentlyImported); Assert.False(byDefault["old"].RecentlyImported);
        var custom = ByTitle(await Tracks(client, "?pageSize=100&forgottenDays=7&recentImportDays=1"));
        Assert.Equal(InsightTrackStatus.Active, custom["week"].Status);
        Assert.Equal(InsightTrackStatus.Forgotten, custom["weekPast"].Status);
        Assert.True(custom["day"].RecentlyImported); Assert.False(custom["dayOld"].RecentlyImported);
        Assert.Equal(new InsightParametersResponse(7, 1, 5), (await Sum(client, "?forgottenDays=7&recentImportDays=1")).Parameters);
    }

    [Fact]
    public async Task Musical_activity_counts_persisted_versions_and_first_approvals_never_revisions_or_renames()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        var a = NewTrack("A", "a");
        var first = NewSet("S1", 2, Version(AsOf.AddDays(-50), Plan(a)), Version(AsOf.AddDays(-40), Plan(a), AsOf.AddDays(-39)));
        var second = NewSet("S2", 1, Version(AsOf.AddDays(-5), Plan(a), AsOf.AddDays(-4)));
        await Seed(factory, Owner, [a], first, second);
        var all = new InsightActivityCounts(2, 3, 1, 2);
        var summary = await Sum(client, $"?from={Iso(AsOf.AddDays(-45))}");
        Assert.Equal(all, summary.Activity.AllTime);
        Assert.Equal(new InsightActivityCounts(1, 2, 1, 2), summary.Activity.SelectedPeriod);   // S1 was created before the period
        Assert.Equal(2, summary.Sets.ExistingSetCount);
        await Change(factory, Owner, async db =>
        {
            var sets = await db.Sets.ToListAsync();
            foreach (var s in sets) { s.Name += "!"; s.Revision += 4; }
            sets.Single(s => s.Name == "S1!").ApprovedVersion = 1;                                 // approval moved: no new approval event
        });
        var after = await Sum(client, $"?from={Iso(AsOf.AddDays(-45))}");
        Assert.Equal(all, after.Activity.AllTime);
        Assert.Equal(summary.Activity.SelectedPeriod, after.Activity.SelectedPeriod);
    }

    [Fact]
    public async Task Metadata_rankings_use_current_library_metadata_with_normalization_unspecified_and_the_top_limit()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        Track a1 = NewTrack("Artist  A", "one", "House", "Deep House"), a2 = NewTrack("Artist A", "two", "house", "Deep  House");
        Track a3 = NewTrack("artist a", "three", "Techno", "Peak Time"), b = NewTrack("Artist B", "four", "Techno", "Peak Time");
        Track z1 = NewTrack("Zed", "five", "Ambient", "Drone"), z2 = NewTrack("ZED", "six", "Ambient", "Drone"), blank = NewTrack("  ", "seven", "", "");
        await Seed(factory, Owner, [a1, a2, a3, b, z1, z2, blank], NewSet("S1", null, Version(AsOf.AddDays(-5), a1, a2, b)),
            NewSet("S2", null, Version(AsOf.AddDays(-4), a1, blank)), NewSet("S3", null, Version(AsOf.AddDays(-3), a3)), NewSet("S4", null, Version(AsOf.AddDays(-2), z1, z2)));
        var summary = await Sum(client, "?top=2");
        Assert.Equal(new[] { "Artist A", "ZED" }, summary.TopArtists.Items.Select(i => i.Value).ToArray());
        Assert.Equal(new InsightMetricSet(4, 3, 3), summary.TopArtists.Items[0].AllTime);
        Assert.Equal(new InsightMetricSet(1, 1, 1), summary.TopArtists.Unspecified.AllTime);
        Assert.Equal(new[] { "House", "Techno" }, summary.TopGenres.Items.Select(i => i.Value).ToArray());
        Assert.Equal(2, summary.TopSubgenres.Items.Count);
        Assert.Equal(new[] { "Artist A", "ZED", "Artist B" }, (await Sum(client, "?top=25")).TopArtists.Items.Select(i => i.Value).ToArray());
        // The rankings read the current library, not the stored plan snapshots: editing metadata changes past sets' results.
        await Change(factory, Owner, async db => (await db.Tracks.SingleAsync(t => t.Title == "three")).Artist = "Someone Else");
        var edited = await Sum(client, "?top=25");
        Assert.Equal(new InsightMetricSet(3, 2, 2), edited.TopArtists.Items.Single(i => i.Value == "Artist A").AllTime);
        Assert.Contains(edited.TopArtists.Items, i => i.Value == "Someone Else");
    }

    [Fact]
    public async Task Unreadable_counted_plans_give_an_explicit_incomplete_result_that_is_machine_readable_and_leaks_nothing()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        var a = NewTrack("A", "a");
        var good = NewSet("Good", null, Version(AsOf.AddDays(-5), a));
        var broken = NewSet("Broken", null, Version(AsOf.AddDays(-4), "{broken SECRET-MARKER-123"));
        var missing = NewSet("Missing", 5, Version(AsOf.AddDays(-3), a));                          // approved version 5 does not exist
        var historical = NewSet("Historical", null, Version(AsOf.AddDays(-9), "{poison"), Version(AsOf.AddDays(-2), a));
        await Seed(factory, Owner, [a], good, broken, missing, historical);
        var summary = await Sum(client);
        Assert.False(summary.Integrity.Complete);
        Assert.Equal(2, summary.Integrity.UnreadableCountedVersionCount);
        Assert.Equal(new[] { broken.Id, missing.Id }.Order().ToArray(), summary.Integrity.UnreadableSetIds.ToArray());
        Assert.False(summary.Integrity.UnreadableSetIdsTruncated);
        Assert.Equal(new InsightUnreadableReasonsResponse(1, 0, 0, 1), summary.Integrity.UnreadableReasons);
        Assert.Equal(new[] { "usageCounts", "utilization", "classification", "mostUsedTracks", "metadataRankings", "unresolvedTrackReferences" },
            summary.Integrity.ProvisionalResults.ToArray());
        Assert.Equal(new[] { "unreadable_counted_plans", "provisional_results" }, summary.Integrity.WarningCodes.ToArray());
        Assert.Equal(2, summary.Warnings.Count);
        Assert.Equal(new InsightSetsResponse(4, 4, 2, 1, null), summary.Sets);                    // unreadable sets are excluded from usage
        Assert.Equal(2, ByTitle(await Tracks(client))["a"].AllTimeSavedSetCount);                  // good + historical's counted (latest) version
        var tracks = await Tracks(client);
        Assert.False(tracks.Integrity.Complete);
        Assert.Equal(new[] { "usageCounts", "classification" }, tracks.Integrity.ProvisionalResults.ToArray());
        var (_, body) = await Raw(client, Summary);
        foreach (var forbidden in new[] { "SECRET-MARKER", "{broken", "Exception", "System.", "poison", "StackTrace" })
            Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_malformed_version_that_is_not_counted_never_affects_completeness()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        var a = NewTrack("A", "a");
        await Seed(factory, Owner, [a], NewSet("Approved", 2, Version(AsOf.AddDays(-9), "{poison"), Version(AsOf.AddDays(-8), a), Version(AsOf.AddDays(-7), "also {poison")));
        var summary = await Sum(client);
        Assert.True(summary.Integrity.Complete);
        Assert.Empty(summary.Integrity.ProvisionalResults); Assert.Empty(summary.Integrity.WarningCodes); Assert.Empty(summary.Warnings);
        Assert.Equal(1, summary.Library.AllTime.UsedTrackCount);
    }

    [Fact]
    public async Task Owners_never_see_or_infer_each_others_tracks_sets_or_integrity_problems()
    {
        using var factory = Factory(); using var clientA = factory.Client("insights-a"); using var clientB = factory.Client("insights-b");
        Track a1 = NewTrack("Alpha Artist", "alpha one"), a2 = NewTrack("Alpha Artist", "alpha two"), b1 = NewTrack("Beta Secret Artist", "beta one");
        await Seed(factory, "insights-a", [a1, a2], NewSet("A1", null, Version(AsOf.AddDays(-5), a1)), NewSet("A2", null, Version(AsOf.AddDays(-4), a2, b1)));
        var brokenB = NewSet("B broken", null, Version(AsOf.AddDays(-3), "{broken"));
        await Seed(factory, "insights-b", [b1], NewSet("B1", null, Version(AsOf.AddDays(-6), a1, b1)), brokenB);
        var a = await Sum(clientA);
        Assert.Equal(2, a.Library.TrackCount);
        Assert.Equal(new InsightSetsResponse(2, 2, 2, 0, null), a.Sets);
        Assert.Equal(1, a.UnresolvedTrackReferenceCount);                   // A's plan names b1, which belongs to B
        Assert.True(a.Integrity.Complete);                                   // B's malformed plan is invisible to A
        var (_, bodyA) = await Raw(clientA, Summary);
        Assert.DoesNotContain("Beta Secret", bodyA, StringComparison.Ordinal);
        Assert.DoesNotContain(brokenB.Id.ToString(), bodyA, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { "alpha one", "alpha two" }, (await Tracks(clientA)).Tracks.Items!.Select(t => t.Title).Order().ToArray());
        var b = await Sum(clientB);
        Assert.Equal(1, b.Library.TrackCount);
        Assert.Equal(1, b.UnresolvedTrackReferenceCount);                    // B's plan also names a1, which B does not own
        Assert.False(b.Integrity.Complete);
        Assert.Equal(new[] { brokenB.Id }, b.Integrity.UnreadableSetIds.ToArray());
        var (_, bodyB) = await Raw(clientB, Summary);
        Assert.DoesNotContain("Alpha Artist", bodyB, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_approved_scope_classifies_within_approved_sets_only_while_activity_stays_unscoped()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        Track a = NewTrack("A", "a"), b = NewTrack("B", "b"), c = NewTrack("C", "c");
        await Seed(factory, Owner, [a, b, c], NewSet("Approved", 1, Version(AsOf.AddDays(-5), a)), NewSet("Draft", null, Version(AsOf.AddDays(-4), b)));
        var eligible = await Sum(client);
        Assert.Equal(new InsightSetsResponse(2, 2, 2, 1, null), eligible.Sets);
        Assert.Equal(2, eligible.Library.AllTime.UsedTrackCount);
        var approved = await Sum(client, "?scope=approved");
        Assert.Equal(LibraryInsightScope.Approved, approved.Scope);
        Assert.Equal(new InsightSetsResponse(2, 1, 1, 1, null), approved.Sets);
        Assert.Equal(1, approved.Library.AllTime.UsedTrackCount);
        Assert.Equal(2, approved.Classification.NeverUsedCount);             // b only appears in an unapproved set
        Assert.Equal(eligible.Activity, approved.Activity);
        Assert.Equal(InsightTrackStatus.NeverUsed, ByTitle(await Tracks(client, "?scope=approved"))["b"].Status);
    }

    [Fact]
    public async Task Track_listings_are_ordered_deterministically_and_paged_consistently()
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        var tracks = Enumerable.Range(0, 12).Select(i => NewTrack($"Artist {i % 4}", $"Title {i}", importedDaysAgo: 10 + i * 7)).ToList();
        tracks[10] = NewTrack("Tie", "Same", importedDaysAgo: 50); tracks[11] = NewTrack("Tie", "Same", importedDaysAgo: 50);
        Track T(int i) => tracks[i];
        await Seed(factory, Owner, tracks, NewSet("S1", null, Version(AsOf.AddDays(-5), T(0), T(1), T(2), T(3))), NewSet("S2", null, Version(AsOf.AddDays(-4), T(0), T(1))),
            NewSet("S3", null, Version(AsOf.AddDays(-200), T(0), T(4))), NewSet("S4", null, Version(AsOf.AddDays(-300), T(5))));
        static string[] Titles(LibraryInsightTracksResponse response) => response.Tracks.Items!.Select(t => t.Title).ToArray();
        static IOrderedEnumerable<Track> ByImport(IEnumerable<Track> rows) => rows.OrderByDescending(t => t.CreatedAt)
            .ThenBy(t => t.Artist.ToUpperInvariant(), StringComparer.Ordinal).ThenBy(t => t.Title.ToUpperInvariant(), StringComparer.Ordinal).ThenBy(t => t.Id);
        var all = Titles(await Tracks(client, "?pageSize=100"));
        Assert.Equal(ByImport(tracks).Select(t => t.Title).ToArray(), all);                                        // default: newest import first, ties by artist, title, id
        Assert.Equal(ByImport(tracks.Skip(6)).Select(t => t.Title).ToArray(), Titles(await Tracks(client, "?status=neverUsed&pageSize=100")));
        Assert.Equal(new[] { "Title 5", "Title 4" }, Titles(await Tracks(client, "?status=forgotten")));         // oldest last appearance first
        Assert.Equal(new[] { "Title 0", "Title 1", "Title 2", "Title 3", "Title 4", "Title 5" }, Titles(await Tracks(client, "?status=used")));
        Assert.Equal(new[] { "Title 0", "Title 1", "Title 2", "Title 3" }, Titles(await Tracks(client, "?status=active")));
        Assert.Equal(Titles(await Tracks(client, "?status=used")), Titles(await Tracks(client, "?status=used")));   // stable across requests
        var tied = (await Tracks(client, "?pageSize=100")).Tracks.Items!.Where(t => t.Title == "Same").Select(t => t.TrackId).ToArray();
        Assert.Equal(tied.Order().ToArray(), tied);                                                                // equal keys fall back to the track id
        foreach (var sort in new[] { "importedAt", "allTimeSavedSetCount", "lastSavedSetAt", "artist", "title" })
            foreach (var direction in new[] { "asc", "desc" })
            {
                var rows = (await Tracks(client, $"?pageSize=100&sortBy={sort}&direction={direction}")).Tracks.Items!.ToArray();
                Assert.Equal(12, rows.Length);
                IComparable Key(InsightTrackResponse t) => sort switch
                {
                    "importedAt" => t.ImportedAt, "allTimeSavedSetCount" => t.AllTimeSavedSetCount, "lastSavedSetAt" => t.LastSavedSetAt ?? DateTimeOffset.MinValue,
                    "artist" => t.Artist.ToUpperInvariant(), _ => t.Title.ToUpperInvariant()
                };
                for (int i = 1; i < rows.Length; i++)
                {
                    int cmp = sort is "artist" or "title" ? string.CompareOrdinal((string)Key(rows[i - 1]), (string)Key(rows[i])) : Key(rows[i - 1]).CompareTo(Key(rows[i]));
                    Assert.True(direction == "asc" ? cmp <= 0 : cmp >= 0, $"{sort} {direction} out of order at {i}");
                }
            }
        var seen = new List<Guid>();
        for (int page = 1; page <= 3; page++)
        {
            var response = await Tracks(client, $"?pageSize=5&pageNumber={page}");
            Assert.Equal(12, response.Tracks.TotalCount);
            seen.AddRange(response.Tracks.Items!.Select(t => t.TrackId));
        }
        Assert.Equal(12, seen.Distinct().Count());
        Assert.Equal(ByImport(tracks).Select(t => t.Id).ToArray(), seen.ToArray());                                // pages concatenate to the full order
        Assert.Empty((await Tracks(client, "?pageSize=5&pageNumber=4")).Tracks.Items!);
    }

    [Theory]
    [InlineData(Summary + "?from=2026-12-01")]
    [InlineData(Summary + "?from=2026-12-01T10:00:00")]
    [InlineData(Summary + "?to=2026-12-01T10:00:00")]
    [InlineData(Summary + "?from=garbage")]
    [InlineData(Summary + "?from=2027-01-01T00:00:00Z")]
    [InlineData(Summary + "?from=2026-12-02T00:00:00Z&to=2026-12-01T00:00:00Z")]
    [InlineData(Summary + "?from=2026-12-01T00:00:00Z&to=2026-12-01T00:00:00Z")]
    [InlineData(Summary + "?from=2010-01-01T00:00:00Z&to=2026-12-01T00:00:00Z")]
    [InlineData(Summary + "?forgottenDays=6")]
    [InlineData(Summary + "?forgottenDays=731")]
    [InlineData(Summary + "?recentImportDays=0")]
    [InlineData(Summary + "?recentImportDays=366")]
    [InlineData(Summary + "?top=0")]
    [InlineData(Summary + "?top=26")]
    [InlineData(Summary + "?scope=nope")]
    [InlineData(TracksUrl + "?pageSize=101")]
    [InlineData(TracksUrl + "?pageNumber=0")]
    [InlineData(TracksUrl + "?status=nope")]
    [InlineData(TracksUrl + "?sortBy=nope")]
    [InlineData(TracksUrl + "?direction=sideways")]
    [InlineData(TracksUrl + "?sortBy=selectedPeriodSavedSetCount")]
    public async Task Invalid_parameters_are_rejected_with_a_400(string url)
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        var (status, body) = await Raw(client, url);
        Assert.True(status == HttpStatusCode.BadRequest, $"{status}: {body}");
    }

    [Theory]
    [InlineData(Summary + "?forgottenDays=7&recentImportDays=1&top=1")]
    [InlineData(Summary + "?forgottenDays=730&recentImportDays=365&top=25")]
    [InlineData(Summary + "?from=&to=")]
    [InlineData(Summary + "?from=2016-12-15T12:00:00Z&to=2026-12-13T12:00:00Z")]    // 3650 days: the longest accepted span
    [InlineData(Summary + "?to=2030-01-01T00:00:00Z")]
    [InlineData(Summary + "?from=2026-12-15T12:00:00Z")]                           // from equal to asOf is not in the future
    [InlineData(TracksUrl + "?pageSize=100&pageNumber=100000")]
    public async Task Boundary_parameter_values_are_accepted(string url)
    {
        using var factory = Factory(); using var client = factory.Client(Owner);
        var (status, body) = await Raw(client, url);
        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}");
    }
}
