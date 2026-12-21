using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using MixPilot.Application.Abstractions.Identity;
using MixPilot.Domain;
using MixPilot.Infrastructure;
using MixPilot.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace MixPilot.Tests;

public sealed class EnergyProfilePersistenceTests
{
    [Fact]
    public void Migration_has_only_the_approved_table_and_indexes()
    {
        using var db = DesignTimeFactory.Create("Host=design-time.invalid;Port=1;Database=design-time-only;Username=design-time");
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations.Single(m => m.Key.EndsWith("_EnergyProfiles", StringComparison.Ordinal)).Value,
            db.Database.ProviderName!);
        Assert.Equal(3, migration.UpOperations.Count);
        var table = Assert.Single(migration.UpOperations.OfType<CreateTableOperation>());
        Assert.Equal("EnergyProfiles", table.Name);
        Assert.Equal("PK_EnergyProfiles", table.PrimaryKey!.Name);
        Assert.Equal(new[] { "Id" }, table.PrimaryKey.Columns);
        Assert.Empty(table.ForeignKeys);
        Assert.Empty(table.CheckConstraints);
        Assert.Equal(new[] { "CreatedAt", "Id", "Name", "NormalizedName", "OwnerKey", "Points", "Revision", "UpdatedAt" },
            table.Columns.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.All(table.Columns, c => Assert.False(c.IsNullable));
        Assert.Equal(100, table.Columns.Single(c => c.Name == "Name").MaxLength);
        Assert.Equal(100, table.Columns.Single(c => c.Name == "NormalizedName").MaxLength);
        Assert.Equal(4096, table.Columns.Single(c => c.Name == "Points").MaxLength);
        var indexes = migration.UpOperations.OfType<CreateIndexOperation>().ToArray();
        Assert.Equal(2, indexes.Length);
        Assert.All(indexes, index => Assert.Equal("EnergyProfiles", index.Table));
        var unique = Assert.Single(indexes, index => index.IsUnique);
        Assert.Equal(new[] { "OwnerKey", "NormalizedName" }, unique.Columns);
        Assert.Equal("IX_EnergyProfiles_OwnerKey_NormalizedName", unique.Name);
        Assert.Equal(new[] { "OwnerKey", "CreatedAt" }, Assert.Single(indexes, index => !index.IsUnique).Columns);
        Assert.Equal("EnergyProfiles", Assert.IsType<DropTableOperation>(Assert.Single(migration.DownOperations)).Name);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory]
    [InlineData("IX_EnergyProfiles_OwnerKey_NormalizedName", "energy_profile_name_conflict")]
    [InlineData("PK_EnergyProfiles", "resource_conflict")]
    [InlineData("SomeOtherIndex", "resource_conflict")]
    public async Task Only_the_named_unique_index_gets_the_profile_conflict_code(string constraint, string expected)
    {
        // The interceptor throws before EF opens a connection; no server is required or contacted.
        var postgres = new PostgresException("synthetic conflict", "ERROR", "ERROR", "23505", constraintName: constraint);
        var options = new DbContextOptionsBuilder<MixPilotDbContext>().UseNpgsql("Host=unused;Database=unused")
            .AddInterceptors(new FailBeforeSave(new DbUpdateException("synthetic", postgres))).Options;
        await using var db = new MixPilotDbContext(options, new User());
        var error = await Assert.ThrowsAsync<RuleViolation>(() => new EnergyProfileRepository(db,
            NullLogger<EnergyProfileRepository>.Instance).SaveChanges());
        Assert.Equal(expected, error.Code);
        Assert.Equal(409, error.StatusCode);
    }

    [Fact]
    public async Task Points_are_tracked_by_value_and_foreign_writes_are_rejected()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client("owner");
        Guid id;
        await using (var db = factory.OwnerContext("owner"))
        {
            var profile = new EnergyProfile { Id = Guid.NewGuid(), Name = " Peak ", Points = [new(0, 4), new(1, 9)] };
            db.EnergyProfiles.Add(profile);
            await db.SaveChangesAsync();
            id = profile.Id;
            Assert.Equal("PEAK", profile.NormalizedName);
            profile.Points[0] = new(0, 2);
            db.ChangeTracker.DetectChanges();
            Assert.True(db.Entry(profile).Property(p => p.Points).IsModified);
            await db.SaveChangesAsync();
        }
        await using (var db = factory.OwnerContext("owner"))
        {
            var profile = await db.EnergyProfiles.SingleAsync();
            Assert.Equal(2, profile.Points[0].Energy);
            profile.Points = profile.Points.ToArray();
            db.ChangeTracker.DetectChanges();
            Assert.False(db.Entry(profile).Property(p => p.Points).IsModified);
            profile.OwnerKey = "forged-owner";
            var error = await Assert.ThrowsAsync<RuleViolation>(() => db.SaveChangesAsync());
            Assert.Equal("forbidden", error.Code);
        }
        await using var other = factory.OwnerContext("other");
        Assert.Null(await new EnergyProfileRepository(other, NullLogger<EnergyProfileRepository>.Instance).GetById(id));
        var foreign = await other.EnergyProfiles.IgnoreQueryFilters().SingleAsync();
        other.Remove(foreign);
        Assert.Equal("forbidden", (await Assert.ThrowsAsync<RuleViolation>(() => other.SaveChangesAsync())).Code);
    }

    private sealed class User : ICurrentUser { public string OwnerKey => "synthetic"; }
    private sealed class FailBeforeSave(Exception error) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) => throw error;
    }
}
