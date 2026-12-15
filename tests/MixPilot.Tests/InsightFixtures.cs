using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MixPilot.Application.Abstractions.Identity;
using MixPilot.Domain;
using MixPilot.Infrastructure;

namespace MixPilot.Tests;

internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

internal sealed class InsightUser(string ownerKey) : ICurrentUser
{
    public string OwnerKey => ownerKey;
}

/// <summary>A set version to seed: its creation time, plan text and optional first-approval time.</summary>
internal sealed record VersionSpec(DateTimeOffset At, string Json, DateTimeOffset? ApprovedAt = null);

/// <summary>Synthetic data only. Plans are produced by the real <c>SetPlan</c> serializer unless raw JSON is given.</summary>
internal static class InsightFixtures
{
    public static readonly DateTimeOffset AsOf = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly SetRequirements Requirements = new(3600, 120m, 126m, null, null, null, EnergyCurve.GradualBuild,
        SetMode.Planning, "HU", []);

    public static Track NewTrack(string artist, string title, string genre = "House", string subgenre = "Progressive House",
        double importedDaysAgo = 200, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(), Artist = artist, Title = title, DurationSeconds = 300, Bpm = 124, Energy = 5, MusicalKey = "8A",
        Genre = genre, Subgenre = subgenre, Rights = new() { CanReference = true },
        CreatedAt = AsOf.AddDays(-importedDaysAgo), UpdatedAt = AsOf.AddDays(-importedDaysAgo)
    };

    public static string Plan(params Track[] tracks) => JsonSerializer.Serialize(new SetPlan(Requirements,
        tracks.Select((t, i) => new PlannedTrack(i + 1, t.Snapshot(), false, 0.9, ["synthetic"])).ToArray(), [])
    { Origin = new("generated") });

    public static VersionSpec Version(DateTimeOffset at, string json, DateTimeOffset? approvedAt = null) => new(at, json, approvedAt);
    public static VersionSpec Version(DateTimeOffset at, params Track[] tracks) => new(at, Plan(tracks));

    public static DjSet NewSet(string name, int? approvedVersion, params VersionSpec[] versions)
    {
        var set = new DjSet
        {
            Id = Guid.NewGuid(), Name = name, ApprovedVersion = approvedVersion, Revision = versions.Length,
            CreatedAt = versions[0].At, UpdatedAt = versions[^1].At
        };
        for (int i = 0; i < versions.Length; i++)
            set.Versions.Add(new() { SetId = set.Id, Number = i + 1, CreatedAt = versions[i].At, ApprovedAt = versions[i].ApprovedAt, PlanJson = versions[i].Json });
        return set;
    }

    /// <summary>An in-memory SQLite database with its own context factory, so tests can attach interceptors.</summary>
    public sealed class Sqlite : IAsyncDisposable
    {
        private readonly SqliteConnection connection = new("Data Source=:memory:");
        public Sqlite() { connection.Open(); using var db = Create("setup"); db.Database.EnsureCreated(); }
        public MixPilotDbContext Create(string owner, params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors) => new(
            new DbContextOptionsBuilder<MixPilotDbContext>().UseSqlite(connection).ReplaceService<IModelCustomizer, SqliteTestModelCustomizer>()
                .AddInterceptors(interceptors).Options, new InsightUser(owner));
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    public static async Task Seed(MixPilotDbContext db, IEnumerable<Track> tracks, IEnumerable<DjSet> sets)
    {
        db.Tracks.AddRange(tracks);
        db.Sets.AddRange(sets);
        await db.SaveChangesAsync();
    }

    /// <summary>Deterministic synthetic library: skewed artists, genres and subgenres, some missing metadata, popularity-skewed sets
    /// with several versions (a random one approved), and a few references to tracks that no longer exist.</summary>
    public static (List<Track> Tracks, List<DjSet> Sets) Synthetic(int trackCount, int setCount, int seed, bool deletedReferences = true)
    {
        var random = new Random(seed);
        string[] genres = Enumerable.Range(1, 25).Select(i => $"Genre {i}").ToArray();
        string[] subgenres = Enumerable.Range(1, 120).Select(i => $"Subgenre {i}").ToArray();
        int Skewed(int max) => (int)(max * Math.Pow(random.NextDouble(), 2.2));
        var tracks = new List<Track>(trackCount);
        for (int i = 0; i < trackCount; i++)
        {
            bool missing = random.NextDouble() < 0.05;
            tracks.Add(NewTrack(missing ? "" : $"Artist {Skewed(3000)}", $"Track {i}", missing ? "" : genres[Skewed(genres.Length)],
                missing ? "" : subgenres[Skewed(subgenres.Length)], importedDaysAgo: random.Next(1, 1095),
                id: new Guid(i + 1, 0, 0, [0, 0, 0, 0, 0, 0, 0, (byte)(seed & 0xFF)])));
        }
        var removed = deletedReferences ? tracks.Where((_, i) => i % 100 == 0).ToHashSet() : [];
        var sets = new List<DjSet>(setCount);
        for (int s = 0; s < setCount; s++)
        {
            int versions = random.Next(1, 7);
            var specs = new List<VersionSpec>();
            var chosen = Enumerable.Range(0, random.Next(12, 25)).Select(_ => tracks[Skewed(trackCount)]).DistinctBy(t => t.Id).ToList();
            var start = AsOf.AddDays(-random.Next(1, 900));
            for (int v = 0; v < versions; v++)
            {
                if (v > 0 && chosen.Count > 2) chosen[random.Next(chosen.Count)] = tracks[Skewed(trackCount)];
                specs.Add(new(start.AddHours(v * 5), Plan(chosen.DistinctBy(t => t.Id).ToArray()),
                    random.NextDouble() < 0.2 ? start.AddHours(v * 5 + 1) : null));
            }
            int? approved = random.NextDouble() < 0.4 ? random.Next(1, versions + 1) : null;
            sets.Add(NewSet($"Synthetic set {s}", approved, specs.ToArray()));
        }
        tracks.RemoveAll(removed.Contains);
        return (tracks, sets);
    }
}
