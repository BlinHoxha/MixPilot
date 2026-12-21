using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using MixPilot.Application.Abstractions.Identity;

namespace MixPilot.Infrastructure;

public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<MixPilotDbContext>
{
    public const string ConnectionVariable = "ConnectionStrings__MixPilot";

    public MixPilotDbContext CreateDbContext(string[] args) => Create(Environment.GetEnvironmentVariable(ConnectionVariable));

    // Design-time tooling never guesses a database: without an explicit connection there is no default and nothing is contacted.
    public static MixPilotDbContext Create(string? connection)
    {
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException($"EF design-time tooling needs an explicit database connection. Set the environment variable {ConnectionVariable} to the connection string of a database you chose on purpose. There is no default, and nothing was contacted.");
        return new(new DbContextOptionsBuilder<MixPilotDbContext>().UseNpgsql(connection).Options, new DesignUser());
    }
    private sealed class DesignUser : ICurrentUser { public string OwnerKey => "design-time"; }
}
