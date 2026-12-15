using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MixPilot.Application.Services;
using MixPilot.Contracts;
using MixPilot.Domain;
using MixPilot.Infrastructure;
using MixPilot.Infrastructure.Persistence.Repositories;
using static MixPilot.Tests.InsightFixtures;

namespace MixPilot.Tests;

/// <summary>Records every command so tests can check bounded queries, owner anchoring and cancellation.</summary>
internal sealed class CommandLog(Action<string>? onCommand = null) : DbCommandInterceptor
{
    public List<string> Commands { get; } = [];
    public int Batches => Commands.Count(c => c.Contains("PlanJson", StringComparison.Ordinal));
    private void Record(DbCommand command) { Commands.Add(command.CommandText); onCommand?.Invoke(command.CommandText); }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { Record(command); return new(result); }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<object> result, CancellationToken cancellationToken = default) { Record(command); return new(result); }
}

public sealed class LibraryInsightsRepositoryTests
{
    private const string Owner = "repo-owner";
    private static LibraryInsightService Service(MixPilotDbContext db) => new(new LibraryInsightsRepository(db), new FixedTimeProvider(AsOf));
    private static async Task SeedSets(Sqlite database, string owner, int count, Track track, Func<int, DjSet>? make = null)
    {
        await using var db = database.Create(owner);
        db.Tracks.Add(track);
        db.Sets.AddRange(Enumerable.Range(0, count).Select(i => make?.Invoke(i) ?? NewSet($"S{i}", null, Version(AsOf.AddDays(-5), track))));
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(250, 3)]   // batches of 100, 100 and a short 50
    [InlineData(200, 3)]   // two full batches then one empty batch
    [InlineData(0, 1)]
    public async Task Queries_are_bounded_by_the_batch_count_and_not_by_the_number_of_sets_or_tracks(int sets, int batches)
    {
        await using var database = new Sqlite();
        await SeedSets(database, Owner, Math.Max(sets, 1), NewTrack("A", "a"));
        if (sets == 0) { await using var clean = database.Create(Owner); await clean.Sets.ExecuteDeleteAsync(); }
        var log = new CommandLog();
        await using var db = database.Create(Owner, log);
        await Service(db).Summary(new(), CancellationToken.None);
        Assert.Equal(batches, log.Batches);
        Assert.Equal(1 + batches + 4, log.Commands.Count);              // tracks + set batches + four all-time activity counts
        log.Commands.Clear();
        await Service(db).Summary(new() { From = "2026-12-01T00:00:00Z" }, CancellationToken.None);
        Assert.Equal(1 + batches + 8, log.Commands.Count);              // plus four counts for the selected period
        log.Commands.Clear();
        await Service(db).Tracks(new() { PageSize = 100 }, CancellationToken.None);
        Assert.Equal(1 + batches, log.Commands.Count);
    }

    [Fact]
    public async Task A_pre_cancelled_request_stops_immediately_and_a_cancelled_request_reads_no_further_batches()
    {
        await using var database = new Sqlite();
        await SeedSets(database, Owner, 350, NewTrack("A", "a"));
        var immediate = new CommandLog();
        await using (var db = database.Create(Owner, immediate))
        {
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(db).Summary(new(), cancelled.Token));
        }
        Assert.Empty(immediate.Commands);
        using var source = new CancellationTokenSource();
        var log = new CommandLog(sql => { if (sql.Contains("PlanJson", StringComparison.Ordinal)) source.Cancel(); });
        await using (var db = database.Create(Owner, log))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(db).Summary(new(), source.Token));
        Assert.Equal(1, log.Batches);                            // cancelled during the first batch: no second batch is requested
    }

    [Fact]
    public async Task Every_statement_that_reads_set_versions_is_anchored_to_the_owner_filtered_sets_and_owners_never_mix()
    {
        await using var database = new Sqlite();
        var mine = NewTrack("Mine", "m"); var theirs = NewTrack("Theirs", "t");
        await SeedSets(database, Owner, 3, mine);
        await SeedSets(database, "someone-else", 5, theirs);
        var log = new CommandLog();
        await using var db = database.Create(Owner, log);
        var service = Service(db);
        var summary = await service.Summary(new() { From = "2026-12-01T00:00:00Z" }, CancellationToken.None);
        await service.Tracks(new(), CancellationToken.None);
        Assert.Equal(3, summary.Sets.ExistingSetCount);
        Assert.Equal(1, summary.Library.TrackCount);
        Assert.Equal("Mine", summary.TopArtists.Items.Single().Value);
        var versionReads = log.Commands.Where(c => c.Contains("SetVersion", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(versionReads);
        Assert.All(versionReads, sql => Assert.Contains("OwnerKey", sql, StringComparison.Ordinal));   // never a bare SetVersion query
        Assert.All(log.Commands, sql => Assert.Contains("OwnerKey", sql, StringComparison.Ordinal));
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationSensitiveCollection { public const string Name = "allocation-sensitive"; }

/// <summary>Process-wide allocation is measured, so these tests must not run alongside others.</summary>
[Collection(AllocationSensitiveCollection.Name)]
public sealed class LibraryInsightsAllocationTests
{
    private const string Owner = "alloc-owner";
    private static LibraryInsightService Service(MixPilotDbContext db) => new(new LibraryInsightsRepository(db), new FixedTimeProvider(AsOf));

    [Fact]
    public async Task Only_counted_versions_are_materialized_and_historical_versions_cannot_affect_the_result()
    {
        await using var database = new Sqlite();
        var a = NewTrack("A", "a");
        string poison = "POISON" + new string('x', 200_000);
        DjSet Make(int i) => NewSet($"S{i}", 2, Enumerable.Range(0, 20).Select(v => v == 1 ? Version(AsOf.AddDays(-5), a) : Version(AsOf.AddDays(-5 - v), poison)).ToArray());
        await Seed(database, 20, a, Make);          // 20 sets x 19 poisoned historical versions of 200 KB each (~76 MB)
        await using var db = database.Create(Owner);
        var service = Service(db);
        await service.GetUsage(service.Resolve(new()), CancellationToken.None);   // warm-up: EF model and query compilation allocate once
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long before = GC.GetTotalAllocatedBytes(true);
        var usage = await service.GetUsage(service.Resolve(new()), CancellationToken.None);
        long allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.True(usage.IsAuthoritative);                      // poisoned non-counted versions are never read or parsed
        Assert.Equal(20, usage.Tracks.Single().AllTimeSavedSetCount);
        // Reading the 380 historical versions would allocate about 150 MB (76 million UTF-16 characters).
        Assert.True(allocated < 10_000_000, $"Allocated {allocated:N0} bytes: historical versions appear to be materialized.");
    }

    private static async Task Seed(Sqlite database, int count, Track track, Func<int, DjSet> make)
    {
        await using var db = database.Create(Owner);
        db.Tracks.Add(track);
        db.Sets.AddRange(Enumerable.Range(0, count).Select(make));
        await db.SaveChangesAsync();
    }
}
