using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MixPilot.Application.Services;
using MixPilot.Contracts;
using MixPilot.Domain;
using MixPilot.Infrastructure;
using MixPilot.Infrastructure.Persistence.Repositories;
using Xunit.Abstractions;
using static MixPilot.Tests.InsightFixtures;

namespace MixPilot.Tests;

/// <summary>Opt-in measurement (MIXPILOT_TEST_PERF=1; the PostgreSQL run also needs MIXPILOT_TEST_POSTGRES). Never part of default CI.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PerformanceFactAttribute : FactAttribute
{
    public PerformanceFactAttribute(bool postgres = false)
    {
        if (Environment.GetEnvironmentVariable("MIXPILOT_TEST_PERF") != "1") Skip = "Set MIXPILOT_TEST_PERF=1 to run the library-insights performance measurement.";
        else if (postgres && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PostgresFixture.Variable)))
            Skip = $"Set {PostgresFixture.Variable} to run the PostgreSQL performance measurement.";
    }
}

[Collection(AllocationSensitiveCollection.Name)]
public sealed class LibraryInsightsPerformanceTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Owner = "performance-owner";
    // The approved fixture is 20,000 tracks and 2,000 sets; the overrides only speed up local iteration, never an acceptance run.
    private static readonly int TrackCount = int.TryParse(Environment.GetEnvironmentVariable("MIXPILOT_PERF_TRACKS"), out var tracks) ? tracks : 20_000;
    private static readonly int SetCount = int.TryParse(Environment.GetEnvironmentVariable("MIXPILOT_PERF_SETS"), out var sets) ? sets : 2_000;
    private static readonly int WarmRuns = int.TryParse(Environment.GetEnvironmentVariable("MIXPILOT_PERF_WARM"), out var warm) ? warm : 10;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private readonly PostgresFixture fixture = new();
    public Task InitializeAsync() => fixture.InitializeAsync();
    public Task DisposeAsync() => fixture.DisposeAsync();

    private sealed record Sample(double Seconds, double PeakHeapMb, double AllocatedMb);

    private static async Task Fill(MixPilotDbContext db)
    {
        var (tracks, sets) = Synthetic(TrackCount, SetCount, seed: 42);
        for (int i = 0; i < tracks.Count; i += 2_000) { db.Tracks.AddRange(tracks.Skip(i).Take(2_000)); await db.SaveChangesAsync(); db.ChangeTracker.Clear(); }
        for (int i = 0; i < sets.Count; i += 100) { db.Sets.AddRange(sets.Skip(i).Take(100)); await db.SaveChangesAsync(); db.ChangeTracker.Clear(); }
    }

    private static async Task<Sample> Measure(Func<Task> request)
    {
        GC.Collect(2, GCCollectionMode.Forced, true); GC.WaitForPendingFinalizers(); GC.Collect();
        long baseline = GC.GetTotalMemory(true), allocated = GC.GetTotalAllocatedBytes(true), peak = baseline;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                long now = GC.GetTotalMemory(false);
                lock (stop) peak = Math.Max(peak, now);
                try { await Task.Delay(50, stop.Token); } catch (OperationCanceledException) { }
            }
        });
        var clock = Stopwatch.StartNew();
        await request();
        clock.Stop();
        long last = GC.GetTotalMemory(false);
        stop.Cancel(); await sampler;
        lock (stop) peak = Math.Max(peak, last);
        return new(clock.Elapsed.TotalSeconds, (peak - baseline) / 1048576.0, (GC.GetTotalAllocatedBytes(true) - allocated) / 1048576.0);
    }

    private void Report(string provider, string name, IReadOnlyList<Sample> runs)
    {
        var warm = runs.Skip(1).Select(r => r.Seconds).Order().ToArray();
        double median = warm[warm.Length / 2], p95 = warm[Math.Min(warm.Length - 1, (int)Math.Ceiling(warm.Length * 0.95) - 1)];
        double heap = runs.Max(r => r.PeakHeapMb);
        string line = $"{provider,-10} {name,-44} cold {runs[0].Seconds,5:F2}s | warm min {warm[0],5:F2} median {median,5:F2} p95 {p95,5:F2} max {warm[^1],5:F2} s | peak managed-heap growth {heap,6:F1} MB | allocated {runs.Max(r => r.AllocatedMb),7:F0} MB";
        output.WriteLine(line);
        File.AppendAllText(OutputPath, line + Environment.NewLine);
        Assert.True(median <= 3.0, $"{provider} {name}: warm median {median:F2}s exceeds 3.0s");
        Assert.True(runs[0].Seconds <= 4.5 && warm[^1] <= 4.5, $"{provider} {name}: cold {runs[0].Seconds:F2}s or warm max {warm[^1]:F2}s exceeds 4.5s");
        Assert.True(heap <= 150, $"{provider} {name}: peak managed-heap growth {heap:F1} MB exceeds 150 MB");
    }

    private static string OutputPath => Environment.GetEnvironmentVariable("MIXPILOT_PERF_OUTPUT") ?? Path.Combine(Path.GetTempPath(), "mixpilot-insights-performance.txt");

    private void Header(string provider, string version)
    {
        string text = $"== {DateTimeOffset.Now:u} | {provider} {version} | {TrackCount} tracks, {SetCount} sets | {RuntimeInformation.OSDescription} | {RuntimeInformation.FrameworkDescription} | " +
            $"{Environment.ProcessorCount} logical cores | {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1048576} MB available | " +
#if DEBUG
            "Debug";
#else
            "Release";
#endif
        output.WriteLine(text);
        File.AppendAllText(OutputPath, text + Environment.NewLine);
    }

    private async Task Run(string provider, (string Name, Func<Task> Request)[] requests)
    {
        foreach (var (name, request) in requests)
        {
            var runs = new List<Sample> { await Measure(request) };
            for (int i = 0; i < WarmRuns; i++) runs.Add(await Measure(request));
            Report(provider, name, runs);
        }
    }

    [PerformanceFact]
    public async Task Sqlite_through_the_HTTP_pipeline_meets_the_budget()
    {
        using var factory = new ApiFactory(services => { services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(new FixedTimeProvider(AsOf)); });
        using var client = factory.Client(Owner);
        await using (var db = factory.OwnerContext(Owner)) await Fill(db);
        await using (var db = factory.OwnerContext(Owner)) Header("SQLite", await ScalarVersion(db));
        async Task Get(string url) { using var response = await client.GetAsync(url); response.EnsureSuccessStatusCode(); await response.Content.ReadAsByteArrayAsync(); }
        await Run("SQLite", [
            ("summary", () => Get("/api/v1/insights/library/summary")),
            ("summary with a 90-day period", () => Get("/api/v1/insights/library/summary?from=2026-09-16T12:00:00Z")),
            ("tracks forgotten, page 1 of 50", () => Get("/api/v1/insights/library/tracks?status=forgotten&pageSize=50")),
            ("tracks neverUsed, page 1 of 100", () => Get("/api/v1/insights/library/tracks?status=neverUsed&pageSize=100")),
            ("tracks all by usage, deep page", () => Get("/api/v1/insights/library/tracks?sortBy=allTimeSavedSetCount&direction=desc&pageNumber=" + Math.Max(1, TrackCount / 200) + "&pageSize=100"))]);
    }

    [PerformanceFact(postgres: true)]
    public async Task PostgreSql_through_the_service_meets_the_budget()
    {
        await using (var db = fixture.Create(Owner)) await Fill(db);
        await using var context = fixture.Create(Owner);
        Header("PostgreSQL", await ScalarVersion(context));
        var service = new LibraryInsightService(new LibraryInsightsRepository(context), new FixedTimeProvider(AsOf));
        await Run("PostgreSQL", [
            ("summary", () => service.Summary(new(), CancellationToken.None)),
            ("summary with a 90-day period", () => service.Summary(new() { From = "2026-09-16T12:00:00Z" }, CancellationToken.None)),
            ("tracks forgotten, page 1 of 50", () => service.Tracks(new() { Status = InsightTrackStatusFilter.Forgotten, PageSize = 50 }, CancellationToken.None)),
            ("tracks neverUsed, page 1 of 100", () => service.Tracks(new() { Status = InsightTrackStatusFilter.NeverUsed, PageSize = 100 }, CancellationToken.None)),
            ("tracks all by usage, deep page", () => service.Tracks(new() { SortBy = InsightTrackSort.AllTimeSavedSetCount, Direction = OrderDirection.Desc, PageNumber = Math.Max(1, TrackCount / 200), PageSize = 100 }, CancellationToken.None))]);
    }

    private static async Task<string> ScalarVersion(MixPilotDbContext db)
    {
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = connection is SqliteConnection ? "select sqlite_version()" : "show server_version";
            return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "?";
        }
        finally { await connection.CloseAsync(); }
    }
}
