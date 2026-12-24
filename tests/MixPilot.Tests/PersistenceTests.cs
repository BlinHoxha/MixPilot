using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MixPilot.Application.Abstractions.Identity;
using MixPilot.Application.Services;
using MixPilot.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using MixPilot.Domain;
using MixPilot.Infrastructure;

namespace MixPilot.Tests;

public sealed class PersistenceTests
{
    private sealed class User(string key) : ICurrentUser { public string OwnerKey => key; }

    [Fact]
    public async Task Database_detects_two_concurrent_writers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MixPilotDbContext>().UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SqliteTestModelCustomizer>().Options;
        await using var first = new MixPilotDbContext(options, new User("owner"));
        await first.Database.EnsureCreatedAsync();
        var track = new Track { Id = Guid.NewGuid(), Artist = "A", Title = "B", DurationSeconds = 300 };
        first.Tracks.Add(track); await first.SaveChangesAsync();
        await using var second = new MixPilotDbContext(options, new User("owner"));
        var competing = await second.Tracks.SingleAsync();
        track.Title = "First edit"; track.Revision++; await first.SaveChangesAsync();
        competing.Title = "Second edit"; competing.Revision++;
        Assert.Equal("revision_conflict", (await Assert.ThrowsAsync<RuleViolation>(() => new TrackRepository(second, NullLogger<TrackRepository>.Instance).SaveChanges(default))).Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void Design_time_factory_requires_an_explicit_connection(string? connection)
    {
        var error = Assert.Throws<InvalidOperationException>(() => DesignTimeFactory.Create(connection));
        Assert.Contains(DesignTimeFactory.ConnectionVariable, error.Message);
        Assert.DoesNotContain("localhost", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5432", error.Message);
    }

    [Fact]
    public void Design_time_factory_uses_the_supplied_connection_without_connecting()
    {
        using var db = DesignTimeFactory.Create("Host=design-time.invalid;Port=1;Database=design-time-only;Username=design-time");
        string connection = db.Database.GetConnectionString()!;
        Assert.Contains("design-time.invalid", connection);
        Assert.DoesNotContain("5432", connection);
    }

    [Fact]
    public void PostgreSql_migration_generates_schema_without_a_server()
    {
        using var db = DesignTimeFactory.Create("Host=design-time.invalid;Port=1;Database=design-time-only;Username=design-time");
        Assert.Equal(7, db.Database.GetMigrations().Count());
        string script = db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("CREATE TABLE \"Tracks\"", script);
        Assert.Contains("CREATE TABLE \"Accounts\"", script);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_Accounts_OwnerKey\"", script);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_Accounts_Issuer_Subject\"", script);
        Assert.Contains("CREATE TABLE \"EnergyProfiles\"", script);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_EnergyProfiles_OwnerKey_NormalizedName\"", script);
        Assert.Contains("CREATE TABLE \"SetVersion\"", script);
        Assert.Contains("ADD \"ApprovedVersion\"", script);
        Assert.Contains("ADD \"ApprovedAt\"", script);
        Assert.Contains("CREATE TABLE \"IdempotencyRecords\"", script);
        Assert.Contains("IX_IdempotencyRecords_OwnerKey_Key", script);
        Assert.Contains("FK_CollectionTrack_Tracks_TrackId", script);
        Assert.Contains("ADD \"Album\" character varying(200) NOT NULL DEFAULT ''", script);
        Assert.Contains("ADD \"Label\" character varying(200) NOT NULL DEFAULT ''", script);
        Assert.Contains("ADD \"ReleaseDate\" date", script);
        Assert.Contains("ADD \"Subgenre\" character varying(100) NOT NULL DEFAULT ''", script);
        Assert.Contains("ADD \"Tags\" character varying(1000) NOT NULL DEFAULT ''", script);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Domain_and_contracts_do_not_reference_infrastructure_or_the_host()
    {
        foreach (var assembly in new[] { typeof(Track).Assembly, typeof(Contracts.TrackResponse).Assembly, typeof(TrackService).Assembly })
        {
            var names = assembly.GetReferencedAssemblies().Select(a => a.Name ?? "");
            Assert.DoesNotContain(names, n => n.Contains("EntityFrameworkCore") || n.Contains("MixPilot.Infrastructure") || n.Contains("MixPilot.Api"));
        }
    }
}

