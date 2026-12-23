using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MixPilot.Infrastructure;

namespace MixPilot.Tests;

public sealed class DatabaseConfigurationTests
{
    private const string Canary = "canary-secret-7f3a";

    private static IServiceCollection Compose(string? connection)
    {
        var settings = new Dictionary<string, string?> { ["ConnectionStrings:MixPilot"] = connection };
        return new ServiceCollection().AddMixPilot(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    [InlineData("not a connection string")]
    [InlineData("Host=;Database=d")]
    [InlineData("Host=h;Database=")]
    [InlineData("Host=h;Port=not-a-number;Database=d")]
    [InlineData("Username=u;Password=" + Canary)]
    [InlineData("Host=h;Password=" + Canary)]
    [InlineData("Host=h;Database=d;Port=not-a-number;Password=" + Canary)]
    [InlineData("Host=h;Database=d;Password=" + Canary + ";Unknown-Keyword=1")]
    public void Missing_or_invalid_connection_fails_closed_without_echoing_the_value(string? connection)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Compose(connection));
        Assert.Contains("ConnectionStrings:MixPilot", exception.Message);
        Assert.Contains("There is no default", exception.Message);
        Assert.DoesNotContain(Canary, exception.ToString());
        Assert.Null(exception.InnerException);
    }

    [Theory]
    [InlineData("Host=config-test.invalid;Port=1;Database=config-test;Username=config-test")]
    [InlineData("database=config-test; HOST=config-test.invalid ;port=1;Username=config-test;")]
    public void Explicit_connection_is_accepted_and_registered_unchanged(string connection)
    {
        using var provider = Compose(connection).BuildServiceProvider();
        var options = provider.GetRequiredService<DbContextOptions<MixPilotDbContext>>();
        Assert.Equal(connection, options.Extensions.OfType<RelationalOptionsExtension>().Single().ConnectionString);
    }

    [Fact]
    public async Task Composing_and_resolving_options_makes_no_connection_attempt()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var provider = Compose($"Host=127.0.0.1;Port={port};Database=config-test;Username=config-test").BuildServiceProvider();
        _ = provider.GetRequiredService<DbContextOptions<MixPilotDbContext>>();
        await Task.Delay(500);
        Assert.False(listener.Pending(), "composition must not connect to the configured host");
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void Host_without_a_connection_does_not_start(string environment)
    {
        using var factory = new ApiFactory().WithWebHostBuilder(builder =>
            builder.UseEnvironment(environment).UseSetting("ConnectionStrings:MixPilot", ""));
        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("ConnectionStrings:MixPilot", exception.ToString());
    }
}
