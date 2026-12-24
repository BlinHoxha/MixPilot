using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Framework.Contracts.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using MixPilot.Api;
using MixPilot.Contracts;
using MixPilot.Domain;
using MixPilot.Infrastructure.Persistence.Repositories;

namespace MixPilot.Tests;

public sealed class AccountTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // A test subject that is authenticated but has no account (the test provisioner is skipped).
    private static HttpClient NoAccount(ApiFactory factory, string subject, string? verified = null, string? email = null)
    {
        var client = factory.Client(subject);
        client.DefaultRequestHeaders.Add("X-Test-Account", "none");
        if (verified is not null) client.DefaultRequestHeaders.Add("X-Test-Email-Verified", verified);
        if (email is not null) client.DefaultRequestHeaders.Add("X-Test-Email", email);
        return client;
    }

    private static async Task<AccountResponse> Body(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<CommonResult<AccountResponse>>(Json))!.Data!;

    private static async Task<string> Code(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]!.GetValue<string>();

    [Fact]
    public async Task Bootstrap_creates_the_account_once_and_is_idempotent()
    {
        using var factory = new ApiFactory();
        var subject = Guid.NewGuid().ToString();
        using var client = NoAccount(factory, subject);
        using var first = await client.PostAsync("/api/v1/me", null);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var created = await Body(first);
        using var second = await client.PostAsync("/api/v1/me", null);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(created.AccountId, (await Body(second)).AccountId);
        Assert.Equal(("active", "free", true), (created.Status, created.Plan, created.EmailVerified));
        Assert.False(created.Limits.Enforced);
        using var get = await client.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.DoesNotContain("owner", await get.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        await using var db = factory.AccountsContext();
        Assert.Single(await db.Accounts.Where(a => a.Subject == subject).ToListAsync());
    }

    [Fact]
    public async Task Owner_keys_are_random_uppercase_unique_and_not_derived_from_claims()
    {
        using var factory = new ApiFactory();
        var subjects = Enumerable.Range(0, 25).Select(_ => Guid.NewGuid().ToString()).ToArray();
        foreach (var subject in subjects)
        {
            using var client = NoAccount(factory, subject);
            using var response = await client.PostAsync("/api/v1/me", null);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
        await using var db = factory.AccountsContext();
        var accounts = await db.Accounts.ToListAsync();
        Assert.Equal(subjects.Length, accounts.Count);
        Assert.Equal(subjects.Length, accounts.Select(a => a.OwnerKey).Distinct().Count());
        Assert.All(accounts, a =>
        {
            Assert.True(AccountKeys.IsOwnerKey(a.OwnerKey));
            Assert.NotEqual(AccountKeys.LegacyOwnerKey(a.Issuer, a.Subject), a.OwnerKey);
        });
    }

    [Theory]
    [InlineData("false", null)]
    [InlineData("maybe", null)]
    [InlineData("true", "none")]
    public async Task Account_creation_needs_verified_email_evidence(string verified, string? email)
    {
        using var factory = new ApiFactory();
        var subject = Guid.NewGuid().ToString();
        using var client = NoAccount(factory, subject, verified, email);
        using var response = await client.PostAsync("/api/v1/me", null);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("email_not_verified", await Code(response));
        await using var db = factory.AccountsContext();
        Assert.Empty(await db.Accounts.Where(a => a.Subject == subject).ToListAsync());
    }

    [Fact]
    public async Task Data_endpoints_need_a_bootstrapped_account()
    {
        using var factory = new ApiFactory();
        using var client = NoAccount(factory, Guid.NewGuid().ToString());
        using var before = await client.GetAsync("/api/v1/sets");
        Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);
        Assert.Equal("account_not_bootstrapped", await Code(before));
        using var me = await client.GetAsync("/api/v1/me");
        Assert.Equal("account_not_bootstrapped", await Code(me));
        using var created = await client.PostAsync("/api/v1/me", null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var after = await client.GetAsync("/api/v1/sets");
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task Anonymous_callers_cannot_bootstrap()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client();
        using var response = await client.PostAsync("/api/v1/me", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(AccountStatus.Suspended, "account_suspended")]
    [InlineData(AccountStatus.PendingDeletion, "account_pending_deletion")]
    [InlineData(AccountStatus.Deleted, "account_deleted")]
    public async Task Accounts_that_are_not_active_are_refused_everywhere_until_reactivated(string status, string code)
    {
        using var factory = new ApiFactory();
        var subject = Guid.NewGuid().ToString();
        using var client = factory.Client(subject);
        using (var ok = await client.GetAsync("/api/v1/sets")) Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        factory.SetAccountStatus(subject, status);
        foreach (var (method, path) in new[] { (HttpMethod.Get, "/api/v1/sets"), (HttpMethod.Get, "/api/v1/me"), (HttpMethod.Post, "/api/v1/me") })
        {
            using var response = await client.SendAsync(new HttpRequestMessage(method, path));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(code, await Code(response));
        }
        factory.SetAccountStatus(subject, AccountStatus.Active);
        using var back = await client.GetAsync("/api/v1/sets");
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
    }

    [Fact]
    public async Task The_same_subject_under_two_issuers_has_two_independent_accounts()
    {
        using var factory = new ApiFactory();
        using (var seed = factory.AccountsContext()) await seed.Database.EnsureCreatedAsync();
        var store = new AccountStore(factory.SqliteOptions());
        var now = DateTimeOffset.UtcNow;
        var a = await store.Create("https://issuer-a.test", "same-subject", AccountKeys.NewOwnerKey(), now, now, default);
        var b = await store.Create("https://issuer-b.test", "same-subject", AccountKeys.NewOwnerKey(), now, now, default);
        Assert.True(a.Created && b.Created);
        Assert.NotEqual(a.Account.Id, b.Account.Id);
        Assert.NotEqual(a.Account.OwnerKey, b.Account.OwnerKey);
        Assert.Equal(a.Account.OwnerKey, (await store.FindByIdentity("https://issuer-a.test", "same-subject", default))!.OwnerKey);
    }

    [Fact]
    public async Task A_lost_creation_race_returns_the_winning_account()
    {
        using var factory = new ApiFactory();
        using (var seed = factory.AccountsContext()) await seed.Database.EnsureCreatedAsync();
        var store = new AccountStore(factory.SqliteOptions());
        var now = DateTimeOffset.UtcNow;
        var winner = await store.Create("https://race.test", "racer", AccountKeys.NewOwnerKey(), now, now, default);
        var loser = await store.Create("https://race.test", "racer", AccountKeys.NewOwnerKey(), now, now, default);
        Assert.True(winner.Created);
        Assert.False(loser.Created);
        Assert.Equal((winner.Account.Id, winner.Account.OwnerKey), (loser.Account.Id, loser.Account.OwnerKey));
        await using var db = factory.AccountsContext();
        Assert.Equal(1, await db.Accounts.CountAsync(a => a.Subject == "racer"));
    }

    [Fact]
    public async Task The_development_provisioner_keeps_the_legacy_owner_key_and_creates_the_account_once()
    {
        using var factory = new ApiFactory();
        using (var seed = factory.AccountsContext()) await seed.Database.EnsureCreatedAsync();
        var provisioner = new DevelopmentAccountProvisioner(new AccountStore(factory.SqliteOptions()), TimeProvider.System);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new("sub", "local-dj"), new("iss", "mixpilot-development")], "Development"));
        var request = new DefaultHttpContext().Request;
        await provisioner.Ensure(user, request, default);
        await provisioner.Ensure(user, request, default);
        await using var db = factory.AccountsContext();
        var account = await db.Accounts.SingleAsync(a => a.Subject == "local-dj");
        Assert.Equal(AccountKeys.LegacyOwnerKey("mixpilot-development", "local-dj"), account.OwnerKey);
    }

    [Theory]
    [InlineData(AccountStatus.Suspended)]
    [InlineData(AccountStatus.PendingDeletion)]
    [InlineData(AccountStatus.Deleted)]
    public async Task Job_claim_skips_jobs_of_accounts_that_are_not_active(string inactive)
    {
        using var factory = new ApiFactory();
        string active = Guid.NewGuid().ToString(), idle = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        foreach (var (subject, created) in new[] { (idle, now.AddSeconds(-10)), (active, now) })
        {
            await using var db = factory.OwnerContext(subject);
            db.SetGenerationJobs.Add(new() { Name = subject, CreatedAt = created, UpdatedAt = created, RequirementsJson = "{}", CorrelationId = subject });
            await db.SaveChangesAsync();
        }
        factory.SetAccountStatus(idle, inactive);
        await using var claimer = factory.AccountsContext();
        var repository = new JobClaimRepository(claimer);
        var first = await repository.ClaimNext(now.AddMinutes(1), default);
        Assert.Equal(AccountKeys.LegacyOwnerKey("test-issuer", active), first!.OwnerKey);
        Assert.Null(await repository.ClaimNext(now.AddMinutes(1), default));
        factory.SetAccountStatus(idle, AccountStatus.Active);
        var second = await repository.ClaimNext(now.AddMinutes(1), default);
        Assert.Equal(AccountKeys.LegacyOwnerKey("test-issuer", idle), second!.OwnerKey);
    }

    // A running job whose lease expired is claimable again only while its account is active (the claim SQL applies the account test to both branches).
    // A job that is already running when its account is suspended is not interrupted or cancelled here: that lifecycle is a separate task.
    [Theory]
    [InlineData(AccountStatus.Suspended)]
    [InlineData(AccountStatus.PendingDeletion)]
    [InlineData(AccountStatus.Deleted)]
    public async Task Expired_lease_jobs_of_accounts_that_are_not_active_are_not_reclaimed(string inactive)
    {
        using var factory = new ApiFactory();
        string subject = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        await using (var db = factory.OwnerContext(subject))
        {
            db.SetGenerationJobs.Add(new()
            {
                Name = "stalled", CreatedAt = now.AddMinutes(-30), UpdatedAt = now.AddMinutes(-20), RequirementsJson = "{}", CorrelationId = subject,
                Status = "running", LeaseExpiresAt = now.AddMinutes(-10), Attempts = 1
            });
            await db.SaveChangesAsync();
        }
        factory.SetAccountStatus(subject, inactive);
        await using var claimer = factory.AccountsContext();
        var repository = new JobClaimRepository(claimer);
        Assert.Null(await repository.ClaimNext(now, default));
        factory.SetAccountStatus(subject, AccountStatus.Active);
        var claimed = await repository.ClaimNext(now, default);
        Assert.Equal(AccountKeys.LegacyOwnerKey("test-issuer", subject), claimed!.OwnerKey);
    }

    // A job whose OwnerKey has no Account row (for example after the account row was removed) is never claimed: the claim only accepts jobs of ACTIVE accounts.
    // The orphan jobs are older than the active account's job, so a claim that ignores the account would return an orphan first.
    [Fact]
    public async Task Jobs_of_an_owner_without_an_account_are_never_claimed()
    {
        using var factory = new ApiFactory();
        string active = Guid.NewGuid().ToString(), orphan = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        await using (var db = factory.OwnerContext(orphan))
        {
            db.SetGenerationJobs.Add(new() { Name = "orphan queued", CreatedAt = now.AddMinutes(-40), UpdatedAt = now.AddMinutes(-40), RequirementsJson = "{}", CorrelationId = "orphan-queued" });
            db.SetGenerationJobs.Add(new()
            {
                Name = "orphan stalled", CreatedAt = now.AddMinutes(-30), UpdatedAt = now.AddMinutes(-20), RequirementsJson = "{}", CorrelationId = "orphan-stalled",
                Status = "running", LeaseExpiresAt = now.AddMinutes(-10), Attempts = 1
            });
            await db.SaveChangesAsync();
        }
        await using (var db = factory.OwnerContext(active))
        {
            db.SetGenerationJobs.Add(new() { Name = "active", CreatedAt = now, UpdatedAt = now, RequirementsJson = "{}", CorrelationId = "active" });
            await db.SaveChangesAsync();
        }
        await using (var admin = factory.AccountsContext())
            await admin.Accounts.Where(a => a.Issuer == "test-issuer" && a.Subject == orphan).ExecuteDeleteAsync();
        await using var claimer = factory.AccountsContext();
        var repository = new JobClaimRepository(claimer);
        var claimed = await repository.ClaimNext(now.AddMinutes(1), default);
        Assert.Equal(AccountKeys.LegacyOwnerKey("test-issuer", active), claimed!.OwnerKey);
        Assert.Null(await repository.ClaimNext(now.AddMinutes(1), default));
    }

    // Authentication without an account is enough for the anonymous health endpoints: the account check must not run for them.
    [Fact]
    public async Task An_authenticated_caller_without_an_account_can_still_reach_the_anonymous_health_endpoint()
    {
        using var factory = new ApiFactory();
        using var client = NoAccount(factory, Guid.NewGuid().ToString());
        using var response = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var data = await client.GetAsync("/api/v1/sets");
        Assert.Equal(HttpStatusCode.Forbidden, data.StatusCode);
    }

    [Fact]
    public async Task One_accounts_data_is_invisible_to_another_account()
    {
        using var factory = new ApiFactory();
        string a = Guid.NewGuid().ToString(), b = Guid.NewGuid().ToString();
        var track = new Track { Id = Guid.NewGuid(), Artist = "Account A", Title = "Private", IdentityKey = "account-a-private", DurationSeconds = 300, Rights = new() { CanReference = true } };
        await using (var db = factory.OwnerContext(a)) { db.Tracks.Add(track); await db.SaveChangesAsync(); }
        using var owner = factory.Client(a);
        using var other = factory.Client(b);
        using (var own = await owner.GetAsync($"/api/v1/tracks/{track.Id}")) Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        using var foreign = await other.GetAsync($"/api/v1/tracks/{track.Id}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var delete = await other.DeleteAsync($"/api/v1/tracks/{track.Id}?expectedRevision=1");
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> RealHost(bool developmentIdentity) =>
        new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(developmentIdentity ? "Development" : "Production");
            builder.UseSetting("Authentication:UseDevelopmentIdentity", developmentIdentity ? "true" : "false");
            builder.UseSetting("Authentication:Authority", "https://issuer.example.test");
            builder.UseSetting("Authentication:Audience", "mixpilot-api");
            builder.UseSetting("Jobs:Enabled", "false");
            builder.UseSetting("ConnectionStrings:MixPilot", "Host=account-test.invalid;Port=1;Database=account-test-only;Username=account-test");
        });

    [Fact]
    public void The_development_provisioner_is_registered_only_for_the_development_identity()
    {
        using (var hosted = RealHost(developmentIdentity: false))
        {
            using var scope = hosted.Services.CreateScope();
            Assert.Null(scope.ServiceProvider.GetService<IAccountProvisioner>());
        }
        using var development = RealHost(developmentIdentity: true);
        using var devScope = development.Services.CreateScope();
        Assert.IsType<DevelopmentAccountProvisioner>(devScope.ServiceProvider.GetService<IAccountProvisioner>());
    }

    [Fact]
    public void Only_post_me_skips_the_account_check_and_only_health_is_anonymous()
    {
        using var factory = new ApiFactory();
        var endpoints = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().ToList();
        static string Describe(Microsoft.AspNetCore.Routing.RouteEndpoint e) =>
            $"{string.Join(',', e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? ["*"])} {e.RoutePattern.RawText}";
        var skipsAccount = endpoints.Where(e => e.Metadata.GetMetadata<AllowWithoutAccountAttribute>() is not null).Select(Describe).ToArray();
        Assert.Equal(["POST api/v1/me"], skipsAccount);
        var anonymous = endpoints.Where(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null)
            .Select(e => e.RoutePattern.RawText ?? "").Order().ToArray();
        Assert.Equal(["/health/live", "/health/ready"], anonymous);
    }
}
