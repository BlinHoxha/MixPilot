using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MixPilot.Infrastructure;
using MixPilot.Application.Abstractions.Identity;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class ApiFactory : WebApplicationFactory<Api.Program>
{
    private readonly string connectionString = $"Data Source=mixpilot-test-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly SqliteConnection keepAliveConnection;
    private readonly Action<IServiceCollection>? configureServices;
    public ApiFactory()
    {
        // Keep the database alive while each context opens its own connection for concurrent hosted-worker access.
        keepAliveConnection = new SqliteConnection(connectionString);
        keepAliveConnection.Open();
    }
    internal ApiFactory(Action<IServiceCollection> configureServices) : this() => this.configureServices = configureServices;
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Jobs:Enabled", "false");
        // Placeholder only: the DbContext is replaced with SQLite below, so this value is never used to connect.
        builder.UseSetting("ConnectionStrings:MixPilot", "Host=api-factory.invalid;Port=1;Database=api-factory-only;Username=api-factory");
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDbContextOptionsConfiguration<MixPilotDbContext>>();
            services.RemoveAll<DbContextOptions<MixPilotDbContext>>(); services.RemoveAll<MixPilotDbContext>();
            services.AddDbContext<MixPilotDbContext>(o => o.UseSqlite(connectionString).ReplaceService<IModelCustomizer, SqliteTestModelCustomizer>());
            services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", _ => { });
            services.RemoveAll<Api.IAccountProvisioner>();
            services.AddScoped<Api.IAccountProvisioner, TestAccountProvisioner>();
            configureServices?.Invoke(services);
        });
    }
    public DbContextOptions<MixPilotDbContext> SqliteOptions() => new DbContextOptionsBuilder<MixPilotDbContext>().UseSqlite(connectionString)
        .ReplaceService<IModelCustomizer, SqliteTestModelCustomizer>().Options;
    // A context for account administration in tests: accounts are not owner-scoped, so the owner key is never read.
    public MixPilotDbContext AccountsContext() => new(SqliteOptions(), new TestUser("accounts-admin"));
    public Account EnsureAccount(string subject)
    {
        using var db = AccountsContext();
        db.Database.EnsureCreated();
        var existing = db.Accounts.SingleOrDefault(a => a.Issuer == "test-issuer" && a.Subject == subject);
        if (existing is not null) return existing;
        var account = new Account
        {
            Id = Guid.NewGuid(), OwnerKey = AccountKeys.LegacyOwnerKey("test-issuer", subject), Issuer = "test-issuer",
            Subject = subject, EmailVerifiedAt = DateTimeOffset.UtcNow
        };
        db.Accounts.Add(account);
        db.SaveChanges();
        return account;
    }
    public void SetAccountStatus(string subject, string status)
    {
        using var db = AccountsContext();
        db.Accounts.Single(a => a.Issuer == "test-issuer" && a.Subject == subject).Status = status;
        db.SaveChanges();
    }
    public MixPilotDbContext OwnerContext(string subject)
    {
        EnsureAccount(subject);
        var ownerKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new[] { "test-issuer", subject }))));
        var options = new DbContextOptionsBuilder<MixPilotDbContext>().UseSqlite(connectionString)
            .ReplaceService<IModelCustomizer, SqliteTestModelCustomizer>().Options;
        return new MixPilotDbContext(options, new TestUser(ownerKey));
    }
    private sealed class TestUser(string key) : ICurrentUser { public string OwnerKey => key; }
    public HttpClient Client(string? subject = null)
    {
        var client = CreateClient(new() { AllowAutoRedirect = false });
        using var scope = Services.CreateScope(); scope.ServiceProvider.GetRequiredService<MixPilotDbContext>().Database.EnsureCreated();
        if (subject is not null) client.DefaultRequestHeaders.Add("X-Test-Subject", subject);
        return client;
    }
    protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) keepAliveConnection.Dispose(); }
}

// SQLite cannot order DateTimeOffset/decimal natively. Test-only conversions preserve UTC ordering
// and exercise real relational constraints/transactions; the production provider remains PostgreSQL.
public sealed class SqliteTestModelCustomizer(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
{
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
        {
            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            if (type == typeof(DateTimeOffset)) property.SetValueConverter(new DateTimeOffsetToBinaryConverter());
            if (type == typeof(decimal)) property.SetValueConverter(new ValueConverter<decimal, double>(v => (double)v, v => (decimal)v));
        }
    }
}

public sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-Subject", out var subject)) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new("sub", subject.ToString()), new("iss", "test-issuer") };
        // Email evidence mimics a provider's signed claims; X-Test-Email: none omits it, X-Test-Email-Verified overrides the flag.
        string email = Request.Headers.TryGetValue("X-Test-Email", out var e) ? e.ToString() : subject + "@test.invalid";
        if (email != "none") claims.Add(new("email", email));
        claims.Add(new("email_verified", Request.Headers.TryGetValue("X-Test-Email-Verified", out var v) ? v.ToString() : "true"));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        return Task.FromResult(AuthenticateResult.Success(new(principal, Scheme.Name)));
    }
}

// Test accounts use the legacy key formula so OwnerContext(subject) keeps addressing the same data. Requests without the test header
// (for example JWT requests) are never provisioned; X-Test-Account: none leaves a test subject without an account.
public sealed class TestAccountProvisioner(MixPilot.Application.Abstractions.Persistence.IAccountStore store) : Api.IAccountProvisioner
{
    public async Task Ensure(ClaimsPrincipal user, Microsoft.AspNetCore.Http.HttpRequest request, CancellationToken ct)
    {
        if (!request.Headers.ContainsKey("X-Test-Subject") || request.Headers["X-Test-Account"] == "none") return;
        string issuer = user.FindFirstValue("iss")!, subject = user.FindFirstValue("sub")!;
        if (await store.FindByIdentity(issuer, subject, ct) is not null) return;
        var now = DateTimeOffset.UtcNow;
        await store.Create(issuer, subject, AccountKeys.LegacyOwnerKey(issuer, subject), now, now, ct);
    }
}
