using Microsoft.EntityFrameworkCore;
using MixPilot.Domain;
using MixPilot.Infrastructure.Persistence.Repositories;

namespace MixPilot.Tests;

// Real PostgreSQL behaviour behind the account foundation: the creation race, unique indexes, the job claim and cross-account isolation.
// Skipped unless MIXPILOT_TEST_POSTGRES points at a disposable server (see PostgresFixture).
public sealed class AccountPostgresTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly PostgresFixture fixture = new();
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(40));
    private CancellationToken Ct => timeout.Token;

    public Task InitializeAsync() => fixture.InitializeAsync();
    public async Task DisposeAsync()
    {
        try { await fixture.DisposeAsync(); }
        finally { timeout.Dispose(); }
    }

    [PostgresFact]
    public async Task Concurrent_bootstrap_of_one_identity_creates_exactly_one_account()
    {
        var store = new AccountStore(fixture.Options());
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(
            () => store.Create("https://pg.test", "race-subject", AccountKeys.NewOwnerKey(), Now, Now, Ct), Ct)));
        Assert.Equal(1, results.Count(r => r.Created));
        Assert.Single(results.Select(r => r.Account.Id).Distinct());
        Assert.Single(results.Select(r => r.Account.OwnerKey).Distinct());
        await using var db = fixture.Create("account-admin");
        Assert.Equal(1, await db.Accounts.CountAsync(a => a.Subject == "race-subject", Ct));
    }

    [PostgresFact]
    public async Task Accounts_have_unique_indexes_on_owner_key_and_on_issuer_with_subject()
    {
        await using var db = fixture.Create("account-admin");
        var definitions = await db.Database.SqlQueryRaw<string>("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'Accounts'").ToListAsync(Ct);
        Assert.Contains(definitions, d => d.Contains("UNIQUE", StringComparison.Ordinal) && d.Contains("(\"OwnerKey\")", StringComparison.Ordinal));
        Assert.Contains(definitions, d => d.Contains("UNIQUE", StringComparison.Ordinal) && d.Contains("(\"Issuer\", \"Subject\")", StringComparison.Ordinal));
    }

    [PostgresFact]
    // Row locking (SKIP LOCKED) is asserted by the existing PostgresIntegrationTests.Claim_skips_an_oldest_row_locked_by_another_transaction
    // and Eight_workers_claim_every_queued_job_exactly_once; this test covers the account-status restriction of the same statement.
    public async Task Job_claim_skips_every_account_that_is_not_active_and_claims_after_reactivation()
    {
        var store = new AccountStore(fixture.Options());
        var owners = new Dictionary<string, string>();
        foreach (var status in new[] { AccountStatus.Active, AccountStatus.Suspended, AccountStatus.PendingDeletion, AccountStatus.Deleted })
        {
            var key = AccountKeys.NewOwnerKey();
            owners[status] = key;
            await store.Create("https://pg.test", status, key, Now, Now, Ct);
            await using var seed = fixture.Create(key);
            seed.SetGenerationJobs.Add(new() { Name = status, CreatedAt = Now, UpdatedAt = Now, RequirementsJson = "{}", CorrelationId = status });
            await seed.SaveChangesAsync(Ct);
            if (status != AccountStatus.Active)
            {
                await using var admin = fixture.Create("account-admin");
                await admin.Accounts.Where(a => a.OwnerKey == key).ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, status), Ct);
            }
        }
        await using var worker = fixture.Create("claim-worker");
        var repository = new JobClaimRepository(worker);
        Assert.Equal(owners[AccountStatus.Active], (await repository.ClaimNext(Now, Ct))!.OwnerKey);
        Assert.Null(await repository.ClaimNext(Now, Ct));
        await using var reactivate = fixture.Create("account-admin");
        await reactivate.Accounts.Where(a => a.OwnerKey == owners[AccountStatus.Suspended]).ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AccountStatus.Active), Ct);
        Assert.Equal(owners[AccountStatus.Suspended], (await repository.ClaimNext(Now, Ct))!.OwnerKey);
    }

    [PostgresFact]
    public async Task Expired_lease_jobs_of_accounts_that_are_not_active_are_not_reclaimed()
    {
        var store = new AccountStore(fixture.Options());
        var key = AccountKeys.NewOwnerKey();
        await store.Create("https://pg.test", "stalled", key, Now, Now, Ct);
        await using (var seed = fixture.Create(key))
        {
            seed.SetGenerationJobs.Add(new()
            {
                Name = "stalled", CreatedAt = Now.AddMinutes(-30), UpdatedAt = Now.AddMinutes(-20), RequirementsJson = "{}", CorrelationId = "stalled",
                Status = "running", LeaseExpiresAt = Now.AddMinutes(-10), Attempts = 1
            });
            await seed.SaveChangesAsync(Ct);
        }
        await using var admin = fixture.Create("account-admin");
        await admin.Accounts.Where(a => a.OwnerKey == key).ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AccountStatus.Suspended), Ct);
        await using var worker = fixture.Create("claim-worker");
        var repository = new JobClaimRepository(worker);
        Assert.Null(await repository.ClaimNext(Now, Ct));
        await admin.Accounts.Where(a => a.OwnerKey == key).ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AccountStatus.Active), Ct);
        Assert.Equal(key, (await repository.ClaimNext(Now, Ct))!.OwnerKey);
    }

    [PostgresFact]
    public async Task Jobs_of_an_owner_without_an_account_are_never_claimed()
    {
        var store = new AccountStore(fixture.Options());
        string active = AccountKeys.NewOwnerKey(), orphan = AccountKeys.NewOwnerKey();
        await store.Create("https://pg.test", "active-owner", active, Now, Now, Ct);
        await using (var seed = fixture.Create(orphan))
        {
            seed.SetGenerationJobs.Add(new() { Name = "orphan queued", CreatedAt = Now.AddMinutes(-40), UpdatedAt = Now.AddMinutes(-40), RequirementsJson = "{}", CorrelationId = "orphan-queued" });
            seed.SetGenerationJobs.Add(new()
            {
                Name = "orphan stalled", CreatedAt = Now.AddMinutes(-30), UpdatedAt = Now.AddMinutes(-20), RequirementsJson = "{}", CorrelationId = "orphan-stalled",
                Status = "running", LeaseExpiresAt = Now.AddMinutes(-10), Attempts = 1
            });
            await seed.SaveChangesAsync(Ct);
        }
        await using (var seed = fixture.Create(active))
        {
            seed.SetGenerationJobs.Add(new() { Name = "active", CreatedAt = Now, UpdatedAt = Now, RequirementsJson = "{}", CorrelationId = "active" });
            await seed.SaveChangesAsync(Ct);
        }
        await using var worker = fixture.Create("claim-worker");
        var repository = new JobClaimRepository(worker);
        Assert.Equal(active, (await repository.ClaimNext(Now, Ct))!.OwnerKey);
        Assert.Null(await repository.ClaimNext(Now, Ct));
    }

    [PostgresFact]
    public async Task One_accounts_rows_are_invisible_and_untouchable_for_another_account()
    {
        string a = AccountKeys.NewOwnerKey(), b = AccountKeys.NewOwnerKey();
        await fixture.EnsureAccountsAsync(a, b);
        var track = new Track { Id = Guid.NewGuid(), Artist = "A", Title = "Private", IdentityKey = "a-private", DurationSeconds = 300, Rights = new() { CanReference = true } };
        var collection = new Collection { Id = Guid.NewGuid(), Name = "A's crate" };
        var job = new SetGenerationJob { Name = "A's job", CreatedAt = Now, UpdatedAt = Now, RequirementsJson = "{}", CorrelationId = "a" };
        await using (var seed = fixture.Create(a))
        {
            seed.Tracks.Add(track); seed.Collections.Add(collection); seed.SetGenerationJobs.Add(job);
            await seed.SaveChangesAsync(Ct);
        }
        await using var other = fixture.Create(b);
        Assert.Empty(await other.Tracks.ToListAsync(Ct));
        Assert.Empty(await other.Collections.ToListAsync(Ct));
        Assert.Empty(await other.SetGenerationJobs.ToListAsync(Ct));
        Assert.Equal(0, await other.Tracks.Where(t => t.Id == track.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Title, "hijacked"), Ct));
        Assert.Equal(0, await other.Collections.Where(c => c.Id == collection.Id).ExecuteDeleteAsync(Ct));
        Assert.Equal(0, await other.SetGenerationJobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "cancelled"), Ct));
        await using var verify = fixture.Create(a);
        Assert.Equal("Private", (await verify.Tracks.SingleAsync(Ct)).Title);
        Assert.Single(await verify.Collections.ToListAsync(Ct));
        Assert.Equal("queued", (await verify.SetGenerationJobs.SingleAsync(Ct)).Status);
    }
}
