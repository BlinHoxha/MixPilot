using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MixPilot.Application.Services;
using MixPilot.Contracts;
using MixPilot.Domain;
using MixPilot.Infrastructure;
using MixPilot.Infrastructure.Persistence.Repositories;
using Xunit.Abstractions;
using static MixPilot.Tests.InsightFixtures;

namespace MixPilot.Tests;

[Collection(AllocationSensitiveCollection.Name)]
public sealed class RediscoveryPostgresTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly PostgresFixture fixture = new();
    public Task InitializeAsync() => fixture.InitializeAsync();
    public Task DisposeAsync() => fixture.DisposeAsync();

    private static SetService Service(MixPilotDbContext db) => new(new SetRepository(db, NullLogger<SetRepository>.Instance),
        new TrackRepository(db, NullLogger<TrackRepository>.Instance), new DjEngine(), NullLogger<SetService>.Instance, new FixedTimeProvider(AsOf),
        new EnergyProfileService(new EnergyProfileRepository(db, NullLogger<EnergyProfileRepository>.Instance),
            NullLogger<EnergyProfileService>.Instance, new FixedTimeProvider(AsOf)), new LibraryInsightsRepository(db));

    private static SetRequirementsRequest Requirements(bool rediscovery) => new()
    {
        DurationSeconds = 3600, MinBpm = 20, MaxBpm = 300,
        Rediscovery = !rediscovery ? null : new()
        { Categories = [RediscoveryCategoryType.NeverUsed, RediscoveryCategoryType.Forgotten, RediscoveryCategoryType.Underused] }
    };

    private sealed class Disposal(PostgresFixture database) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await database.DisposeAsync();
    }

    private static async Task Fill(PostgresFixture database, string owner, int tracks, int sets, int seed)
    {
        var (library, history) = Synthetic(tracks, sets, seed);
        foreach (var track in library) { track.DurationSeconds = 300; track.Bpm ??= 124; track.Energy ??= 5; track.Rights = new() { CanReference = true }; }
        await using var db = database.Create(owner);
        for (int i = 0; i < library.Count; i += 2000) { db.Tracks.AddRange(library.Skip(i).Take(2000)); await db.SaveChangesAsync(); db.ChangeTracker.Clear(); }
        for (int i = 0; i < history.Count; i += 100) { db.Sets.AddRange(history.Skip(i).Take(100)); await db.SaveChangesAsync(); db.ChangeTracker.Clear(); }
    }

    [PostgresFact]
    public async Task Rediscovery_on_PostgreSQL_reads_only_the_callers_history()
    {
        await Fill(fixture, "alpha", 120, 10, 7);
        await using var alone = fixture.Create("alpha");
        var before = (await Service(alone).Journeys(Requirements(true), CancellationToken.None)).Drafts;
        await Fill(fixture, "beta", 120, 40, 8);
        await using var again = fixture.Create("alpha");
        var after = (await Service(again).Journeys(Requirements(true), CancellationToken.None)).Drafts;
        Assert.Equal(before.Select(d => d.Rediscovery), after.Select(d => d.Rediscovery));
        Assert.Equal(before.SelectMany(d => d.Tracks.Select(t => t.TrackId)), after.SelectMany(d => d.Tracks.Select(t => t.TrackId)));
    }

    [PerformanceFact(postgres: true)]
    public async Task History_adds_no_more_than_the_budget()
    {
        foreach (var (sets, budget) in new[] { (500, 3.0), (2000, 3.0), (5000, double.PositiveInfinity) })
        {
            // A database per size: the synthetic ids depend only on the seed.
            const string owner = "performance";
            var database = new PostgresFixture();
            await database.InitializeAsync();
            await using var disposal = new Disposal(database);
            await Fill(database, owner, 5000, sets, 42);
            await using var db = database.Create(owner);
            var service = Service(db);
            async Task<(double Cold, double Median, double Max)> Measure(bool rediscovery)
            {
                var runs = new List<double>();
                for (int i = 0; i < 11; i++)
                {
                    var clock = Stopwatch.StartNew();
                    await service.Journeys(Requirements(rediscovery), CancellationToken.None);
                    runs.Add(clock.Elapsed.TotalSeconds);
                    db.ChangeTracker.Clear();
                }
                var warm = runs.Skip(1).Order().ToArray();
                return (runs[0], warm[warm.Length / 2], warm[^1]);
            }
            var plain = await Measure(false);
            var with = await Measure(true);
            string line = $"5000 tracks {sets,5} sets | journeys ordinary cold {plain.Cold:F2} median {plain.Median:F2} max {plain.Max:F2} s | with rediscovery cold {with.Cold:F2} median {with.Median:F2} max {with.Max:F2} s | added median {with.Median - plain.Median:F2} s";
            output.WriteLine(line);
            if (Environment.GetEnvironmentVariable("MIXPILOT_PERF_OUTPUT") is { } path) File.AppendAllText(path, line + Environment.NewLine);
            Assert.True(with.Median - plain.Median <= budget, line);
        }
    }
}
