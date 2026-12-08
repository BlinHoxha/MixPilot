using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using MixPilot.Application.Services;
using MixPilot.Contracts;
using MixPilot.Domain;
using MixPilot.Infrastructure;
using MixPilot.Infrastructure.Persistence.Repositories;

namespace MixPilot.Tests;

// All connections are to the test fixture's newly created disposable database.
public sealed class EnergyProfilePostgresTests : IAsyncLifetime
{
    private const string Owner = "energy-profile-pg-owner";
    private const string Baseline = "20261128154832_TrackMetadata";
    private readonly PostgresFixture fixture = new();
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(40));
    private CancellationToken Ct => timeout.Token;
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] ExistingTables =
        ["Tracks", "Collections", "CollectionTrack", "Profiles", "Sets", "SetVersion", "SetGenerationJobs", "IdempotencyRecords"];
    public Task InitializeAsync() => fixture.InitializeAsync();
    public async Task DisposeAsync()
    {
        try { await fixture.DisposeAsync(); }
        finally { timeout.Dispose(); }
    }
    private static EnergyProfileService Service(MixPilotDbContext db) => new(
        new EnergyProfileRepository(db, NullLogger<EnergyProfileRepository>.Instance),
        NullLogger<EnergyProfileService>.Instance, TimeProvider.System);
    private static SaveEnergyProfileRequest Save(string name, int revision = 0) => new()
    { Name = name, ExpectedRevision = revision, Points = [new(0, 4), new(1, 9)] };

    [PostgresFact]
    public async Task Migration_preserves_all_existing_tables_through_forward_rollback_and_reapply()
    {
        await using var db = fixture.Create(Owner);
        var migrator = db.GetService<IMigrator>();
        var migration = db.Database.GetMigrations().Single(m => m.EndsWith("_EnergyProfiles", StringComparison.Ordinal));
        await migrator.MigrateAsync(Baseline, Ct);
        await SeedLegacy(db);
        var before = await Fingerprints(db);
        Assert.All(before, row => Assert.StartsWith(row.Key == "SetVersion" ? "2:" : "1:", row.Value));
        await migrator.MigrateAsync(migration, Ct);
        Assert.Equal(before.ToArray(), (await Fingerprints(db)).ToArray());
        Assert.False(db.Database.HasPendingModelChanges());
        var profile = await Service(db).Create(Save("Synthetic peak"), Ct);
        Assert.Equal(1, profile.Revision);
        Assert.Contains(migration, await db.Database.GetAppliedMigrationsAsync(Ct));
        await migrator.MigrateAsync(Baseline, Ct);
        db.ChangeTracker.Clear();
        Assert.DoesNotContain(migration, await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Equal(0L, Convert.ToInt64(await Scalar(db,
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'EnergyProfiles'"), CultureInfo.InvariantCulture));
        Assert.Equal(before.ToArray(), (await Fingerprints(db)).ToArray());
        await migrator.MigrateAsync(migration, Ct);
        Assert.Empty(await db.EnergyProfiles.ToArrayAsync(Ct)); // Rollback deliberately drops profile data.
        Assert.Equal(before.ToArray(), (await Fingerprints(db)).ToArray());
        Assert.False(db.Database.HasPendingModelChanges());
        await Service(db).Create(Save("Reapplied"), Ct);
    }

    private async Task SeedLegacy(MixPilotDbContext db)
    {
        var track = new Track
        {
            Id = Guid.Parse("00000001-0000-0000-0000-000000000000"), Artist = "Synthetic DJ", Title = "Synthetic track",
            Version = "Test mix", Album = "Test album", Label = "Test label", ReleaseDate = new(2025, 1, 1),
            Genre = "House", Subgenre = "Deep House", Tags = ["synthetic"], IdentityKey = "synthetic-identity",
            DurationSeconds = 300, Bpm = 124.5m, MusicalKey = "8A", Energy = 6,
            Rights = new() { CanReference = true }, CreatedAt = Now, UpdatedAt = Now
        };
        var collection = new Collection { Id = Guid.Parse("00000002-0000-0000-0000-000000000000"), Name = "Synthetic collection", CreatedAt = Now, UpdatedAt = Now };
        collection.Tracks.Add(new() { CollectionId = collection.Id, TrackId = track.Id, Position = 1 });
        var requirements = new SetRequirements(300, 110, 140, "House", null, null, EnergyCurve.Wave, SetMode.Planning, "HU", []);
        var plan = new SetPlan(requirements, [new(1, track.Snapshot(), false, 1, ["Synthetic"])], []);
        var set = new DjSet { Id = Guid.Parse("00000003-0000-0000-0000-000000000000"), Name = "Synthetic set", Revision = 2, CreatedAt = Now, UpdatedAt = Now };
        set.Versions.AddRange(Enumerable.Range(1, 2).Select(number => new SetVersion
        { SetId = set.Id, Number = number, CreatedAt = Now.AddMinutes(number), PlanJson = JsonSerializer.Serialize(plan) }));
        db.Tracks.Add(track);
        db.Collections.Add(collection);
        db.Profiles.Add(new() { Id = Guid.Parse("00000004-0000-0000-0000-000000000000"), DisplayName = "Synthetic DJ", PreferredGenre = "House", CreatedAt = Now, UpdatedAt = Now });
        db.Sets.Add(set);
        db.SetGenerationJobs.Add(new()
        {
            Id = Guid.Parse("00000005-0000-0000-0000-000000000000"), Name = "Synthetic job", Status = "succeeded",
            RequirementsJson = "{\"durationSeconds\":300}", ResultSetId = set.Id,
            CorrelationId = "synthetic-migration", CreatedAt = Now, UpdatedAt = Now
        });
        db.IdempotencyRecords.Add(new()
        {
            Id = Guid.Parse("00000006-0000-0000-0000-000000000000"), Key = "synthetic-key", Method = "POST",
            Route = "/api/v1/sets/generate", BodyHash = new string('A', 64), State = "completed", StatusCode = 201,
            ResponseBody = "{}", ContentType = "application/json", CreatedAt = Now, ExpiresAt = Now.AddDays(1)
        });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
    }

    private async Task<SortedDictionary<string, string>> Fingerprints(MixPilotDbContext db)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var table in ExistingTables)
        {
            // Constant table names only; include every column and every owner, with stable row ordering.
            result[table] = (string)(await Scalar(db,
                $"SELECT count(*)::text || ':' || md5(COALESCE(string_agg(row_to_json(t)::text, E'\\n' ORDER BY row_to_json(t)::text), '')) FROM \"{table}\" t"))!;
        }
        return result;
    }
    private async Task<object?> Scalar(MixPilotDbContext db, string sql)
    {
        await db.Database.OpenConnectionAsync(Ct);
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 10;
        return await command.ExecuteScalarAsync(Ct);
    }

    [PostgresFact]
    public async Task Unique_index_maps_to_profile_conflict_and_allows_the_same_name_for_another_owner()
    {
        await using (var db = fixture.Create(Owner)) await Service(db).Create(Save(" Peak "), Ct);
        await using (var db = fixture.Create(Owner))
        {
            // Bypass the friendly pre-check to exercise PostgreSQL's unique-index backstop and error mapping.
            db.EnergyProfiles.Add(new() { Id = Guid.NewGuid(), Name = "pEAK", Points = [new(0, 4), new(1, 9)] });
            var error = await Assert.ThrowsAsync<RuleViolation>(() => new EnergyProfileRepository(db, NullLogger<EnergyProfileRepository>.Instance).SaveChanges(Ct));
            Assert.Equal(409, error.StatusCode);
            Assert.Equal("energy_profile_name_conflict", error.Code);
        }
        await using var other = fixture.Create("other-owner");
        await Service(other).Create(Save("peak"), Ct);
        Assert.Single(await other.EnergyProfiles.ToArrayAsync(Ct));
    }

    [PostgresFact]
    public Task Concurrent_creates_have_one_success_and_one_name_conflict() => Race(rename: false);

    [PostgresFact]
    public Task Concurrent_renames_have_one_success_and_one_name_conflict() => Race(rename: true);

    private async Task Race(bool rename)
    {
        Guid[] ids = [];
        if (rename)
        {
            await using var seed = fixture.Create(Owner);
            ids = [(await Service(seed).Create(Save("First"), Ct)).Id, (await Service(seed).Create(Save("Second"), Ct)).Id];
        }
        var barrier = new SaveBarrier();
        var attempts = Enumerable.Range(0, 2).Select(async i =>
        {
            await using var db = fixture.Create(Owner, barrier);
            try
            {
                if (rename) await Service(db).Update(ids[i], Save(i == 0 ? "Shared" : "SHARED", 1), Ct);
                else await Service(db).Create(Save(i == 0 ? "Shared" : "SHARED"), Ct);
                return (RuleViolation?)null;
            }
            catch (RuleViolation error) { return error; }
        }).ToArray();
        var results = await Task.WhenAll(attempts);
        Assert.Single(results, result => result is null);
        var conflict = Assert.Single(results.OfType<RuleViolation>());
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal("energy_profile_name_conflict", conflict.Code);
        await using var verify = fixture.Create(Owner);
        Assert.Equal(rename ? 2 : 1, await verify.EnergyProfiles.CountAsync(Ct));
        Assert.Single(await verify.EnergyProfiles.Where(p => p.NormalizedName == "SHARED").ToArrayAsync(Ct));
    }
    private sealed class SaveBarrier : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref arrivals) == 2) ready.TrySetResult();
            // Both services must pass the name pre-check before either can write.
            await ready.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    [PostgresFact]
    public async Task Revision_token_rejects_concurrent_update_and_delete()
    {
        Guid id;
        await using (var seed = fixture.Create(Owner)) id = (await Service(seed).Create(Save("Original"), Ct)).Id;
        await using var first = fixture.Create(Owner);
        await using var stale = fixture.Create(Owner);
        var a = (await first.EnergyProfiles.SingleAsync(Ct));
        var b = (await stale.EnergyProfiles.SingleAsync(Ct));
        a.Name = "Winner"; a.Revision++;
        await first.SaveChangesAsync(Ct);
        b.Name = "Loser"; b.Revision++;
        var repository = new EnergyProfileRepository(stale, NullLogger<EnergyProfileRepository>.Instance);
        var update = await Assert.ThrowsAsync<RuleViolation>(() => repository.SaveChanges(Ct));
        Assert.Equal("revision_conflict", update.Code);
        Assert.Equal(409, update.StatusCode);
        stale.ChangeTracker.Clear();
        var old = new EnergyProfile { Id = id, Name = "Original", OwnerKey = Owner, Revision = 1 };
        stale.Attach(old);
        stale.Remove(old);
        var delete = await Assert.ThrowsAsync<RuleViolation>(() => repository.SaveChanges(Ct));
        Assert.Equal("revision_conflict", delete.Code);
        Assert.Equal(409, delete.StatusCode);
    }
}
