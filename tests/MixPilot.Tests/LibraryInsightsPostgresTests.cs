using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MixPilot.Application.Services;
using MixPilot.Contracts;
using MixPilot.Domain;
using MixPilot.Infrastructure;
using MixPilot.Infrastructure.Persistence.Repositories;
using static MixPilot.Tests.InsightFixtures;

namespace MixPilot.Tests;

/// <summary>Runs only with MIXPILOT_TEST_POSTGRES against a disposable database; synthetic data only.</summary>
public sealed class LibraryInsightsPostgresTests : IAsyncLifetime
{
    private const string Owner = "pg-insights-owner";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private readonly PostgresFixture fixture = new();
    public Task InitializeAsync() => fixture.InitializeAsync();
    public Task DisposeAsync() => fixture.DisposeAsync();
    private static LibraryInsightService Service(MixPilotDbContext db) => new(new LibraryInsightsRepository(db), new FixedTimeProvider(AsOf));

    private static async Task<string> Fingerprint(MixPilotDbContext db)
    {
        var service = Service(db);
        var summary = await service.Summary(new() { Top = 25, From = "2026-06-01T00:00:00Z" }, CancellationToken.None);
        var approved = await service.Summary(new() { Top = 10, Scope = LibraryInsightScope.Approved, ForgottenDays = 30, RecentImportDays = 90 }, CancellationToken.None);
        var pages = new List<LibraryInsightTracksResponse>();
        foreach (var query in new LibraryInsightTracksQuery[]
        {
            new() { PageSize = 100 }, new() { Status = InsightTrackStatusFilter.Forgotten, PageSize = 100 },
            new() { Status = InsightTrackStatusFilter.NeverUsed, SortBy = InsightTrackSort.Artist, PageSize = 100, PageNumber = 2 },
            new() { Status = InsightTrackStatusFilter.Used, From = "2026-06-01T00:00:00Z", SortBy = InsightTrackSort.SelectedPeriodSavedSetCount, Direction = OrderDirection.Desc, PageSize = 100 }
        }) pages.Add(await service.Tracks(query, CancellationToken.None));
        return JsonSerializer.Serialize(new { summary, approved, pages }, Json);
    }

    [PostgresFact]
    public async Task Results_are_identical_to_SQLite_and_stay_owner_scoped_with_unreadable_and_historical_plans()
    {
        var (tracks, sets) = Synthetic(400, 120, seed: 11);
        sets.Add(NewSet("broken", null, Version(AsOf.AddDays(-3), "{broken")));
        sets.Add(NewSet("missing approved", 7, Version(AsOf.AddDays(-3), Plan(tracks[0]))));
        sets.Add(NewSet("poisoned history", 2, Version(AsOf.AddDays(-9), "{poison"), Version(AsOf.AddDays(-8), Plan(tracks[1])), Version(AsOf.AddDays(-7), "{poison")));
        var other = NewTrack("Other Owner Artist", "other");
        var otherSets = new[] { NewSet("other", null, Version(AsOf.AddDays(-2), other, tracks[0])), NewSet("other broken", null, Version(AsOf.AddDays(-2), "{x")) };

        await using (var db = fixture.Create(Owner)) await Seed(db, tracks, sets);
        await using (var db = fixture.Create("someone-else")) await Seed(db, [other], otherSets);
        await using var sqlite = new Sqlite();
        await using (var db = sqlite.Create(Owner)) await Seed(db, tracks.Select(Clone), sets.Select(Clone));
        await using (var db = sqlite.Create("someone-else")) await Seed(db, [Clone(other)], otherSets.Select(Clone));

        await using var pg = fixture.Create(Owner);
        await using var lite = sqlite.Create(Owner);
        string postgres = await Fingerprint(pg), relational = await Fingerprint(lite);
        Assert.Equal(relational, postgres);

        var summary = await Service(pg).Summary(new() { Top = 25 }, CancellationToken.None);
        Assert.False(summary.Integrity.Complete);
        Assert.Equal(2, summary.Integrity.UnreadableCountedVersionCount);       // the broken set and the missing approved version
        Assert.Equal(120 + 3, summary.Sets.ExistingSetCount);
        Assert.Equal(tracks.Count, summary.Library.TrackCount);
        Assert.DoesNotContain("Other Owner Artist", postgres, StringComparison.Ordinal);
        await using var neighbour = fixture.Create("someone-else");
        var theirs = await Service(neighbour).Summary(new(), CancellationToken.None);
        Assert.Equal(1, theirs.Library.TrackCount);
        Assert.Equal(1, theirs.UnresolvedTrackReferenceCount);                  // tracks[0] belongs to another owner
        Assert.False(theirs.Integrity.Complete);
    }

    [PostgresFact]
    public async Task Commands_are_bounded_anchored_to_the_owner_and_cancellable_on_PostgreSQL()
    {
        var track = NewTrack("A", "a");
        await using (var db = fixture.Create(Owner))
            await Seed(db, [track], Enumerable.Range(0, 250).Select(i => NewSet($"S{i}", i % 2 == 0 ? 1 : null, Version(AsOf.AddDays(-5), track), Version(AsOf.AddDays(-4), "{poison"))));
        var log = new CommandLog();
        await using (var db = fixture.Create(Owner, log))
        {
            var summary = await Service(db).Summary(new() { From = "2026-12-01T00:00:00Z" }, CancellationToken.None);
            Assert.Equal(1 + 3 + 8, log.Commands.Count);
            Assert.Equal(3, log.Batches);
            Assert.Equal(250, summary.Sets.InScopeSetCount);
            Assert.False(summary.Integrity.Complete);                            // odd-numbered sets count their (poisoned) latest version
            Assert.Equal(125, summary.Integrity.UnreadableCountedVersionCount);
            Assert.Equal(1, summary.Library.AllTime.UsedTrackCount);
            Assert.Equal(125, summary.Sets.ReadableInScopeSetCount);
        }
        Assert.All(log.Commands.Where(c => c.Contains("SetVersion", StringComparison.Ordinal)), sql => Assert.Contains("OwnerKey", sql, StringComparison.Ordinal));
        using var source = new CancellationTokenSource();
        var cancelling = new CommandLog(sql => { if (sql.Contains("PlanJson", StringComparison.Ordinal)) source.Cancel(); });
        await using (var db = fixture.Create(Owner, cancelling))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(db).Summary(new(), source.Token));
        Assert.Equal(1, cancelling.Batches);
    }

    // A fresh object graph for the second database: the first context has already stamped owner keys.
    private static Track Clone(Track t) => new()
    {
        Id = t.Id, Artist = t.Artist, Title = t.Title, DurationSeconds = t.DurationSeconds, Bpm = t.Bpm, Energy = t.Energy, MusicalKey = t.MusicalKey,
        Genre = t.Genre, Subgenre = t.Subgenre, Rights = t.Rights, CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt
    };
    private static DjSet Clone(DjSet s) => new()
    {
        Id = s.Id, Name = s.Name, ApprovedVersion = s.ApprovedVersion, Revision = s.Revision, CreatedAt = s.CreatedAt, UpdatedAt = s.UpdatedAt,
        Versions = s.Versions.Select(v => new SetVersion { SetId = v.SetId, Number = v.Number, CreatedAt = v.CreatedAt, ApprovedAt = v.ApprovedAt, PlanJson = v.PlanJson }).ToList()
    };
}
