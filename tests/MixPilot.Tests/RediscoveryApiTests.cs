using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MixPilot.Api;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;
using MixPilot.Domain;
using MixPilot.Infrastructure.Persistence.Repositories;

namespace MixPilot.Tests;

public sealed class RediscoveryApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<CommonResult<T>>(body, Json)!.Data!;
    }

    private static async Task Seed(ApiFactory factory, string owner, int count, int firstId = 1)
    {
        await using var db = factory.OwnerContext(owner);
        db.Tracks.AddRange(Enumerable.Range(firstId, count).Select(i => new Track
        {
            Id = new Guid(i, 0, 0, new byte[8]), Artist = $"Artist {i}", Title = $"Track {i}", DurationSeconds = 300,
            Bpm = 128, MusicalKey = "8A", Energy = 5, Genre = "House", Rights = new() { CanReference = true }
        }));
        await db.SaveChangesAsync();
    }

    private static SetRequirementsRequest Requirements(bool rediscovery, params RediscoveryCategoryType[] categories) => new()
    {
        DurationSeconds = 1500, MinBpm = 100, MaxBpm = 150,
        Rediscovery = !rediscovery ? null : new() { Categories = categories.Length == 0 ? [RediscoveryCategoryType.NeverUsed] : categories }
    };

    private static Task<HttpResponseMessage> Generate(HttpClient client, SetRequirementsRequest requirements) =>
        client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest { Requirements = requirements }, Json);

    private sealed class Forbidden : ILibraryInsightsRepository
    {
        private static InvalidOperationException Read() => new("History must not be read without Rediscovery.");
        public Task<IReadOnlyList<InsightTrack>> GetTracks(CancellationToken ct) => throw Read();
        public IAsyncEnumerable<CountedSet> StreamCountedSets(InsightScope scope, int batchSize, CancellationToken ct) => throw Read();
        public Task<InsightActivity> CountActivity(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) => throw Read();
    }

    [Fact]
    public async Task Without_the_preference_no_history_is_read_and_no_new_member_appears()
    {
        using var factory = new ApiFactory(services => { services.RemoveAll<ILibraryInsightsRepository>(); services.AddScoped<ILibraryInsightsRepository, Forbidden>(); });
        using var client = factory.Client("plain");
        await Seed(factory, "plain", 30);
        var created = await Generate(client, Requirements(false));
        var set = await Data<SetResponse>(created);
        var journeys = await client.PostAsJsonAsync("/api/v1/sets/journeys", Requirements(false), Json);
        var regenerated = await client.PostAsJsonAsync($"/api/v1/sets/{set.Id}/regenerate",
            new RegenerateSetRequest { ExpectedRevision = set.Revision, Requirements = Requirements(false) }, Json);
        foreach (var response in new[] { created, journeys, regenerated })
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.DoesNotContain("rediscovery", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
        await using var db = factory.OwnerContext("plain");
        foreach (var version in await db.Sets.SelectMany(s => s.Versions).ToArrayAsync())
            Assert.DoesNotContain("Rediscovery", version.PlanJson);
    }

    [Fact]
    public async Task The_preference_is_applied_explained_persisted_and_returned_again()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client("apply");
        await Seed(factory, "apply", 30);
        var first = await Data<SetResponse>(await Generate(client, Requirements(false)));
        var set = await Data<SetResponse>(await Generate(client, Requirements(true)));
        Assert.Equal(RediscoveryStatusType.Applied, set.Rediscovery!.Status);
        Assert.Equal("savedSets", set.Rediscovery.Basis);
        Assert.Equal(30 - first.Tracks.Count, set.Rediscovery.MatchingEligibleTracks);
        Assert.Equal(set.Tracks.Count, set.Rediscovery.SelectedTracks);
        Assert.All(set.Tracks, t => Assert.Equal(RediscoveryCategoryType.NeverUsed, t.Rediscovery));
        Assert.Empty(set.Tracks.Select(t => t.TrackId).Intersect(first.Tracks.Select(t => t.TrackId)));
        Assert.DoesNotContain(set.Tracks.SelectMany(t => t.Reasons), r => r.Contains("play", StringComparison.OrdinalIgnoreCase));
        var reread = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}"));
        Assert.Equal(set.Rediscovery, reread.Rediscovery);
        Assert.Equal(new[] { RediscoveryCategoryType.NeverUsed }, reread.Requirements.Rediscovery!.Categories);
    }

    [Fact]
    public async Task Regeneration_leaves_its_own_set_out_of_the_history()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client("regenerate");
        await Seed(factory, "regenerate", 30);
        var set = await Data<SetResponse>(await Generate(client, Requirements(false)));
        var again = await Data<SetResponse>(await client.PostAsJsonAsync($"/api/v1/sets/{set.Id}/regenerate",
            new RegenerateSetRequest { ExpectedRevision = set.Revision, Requirements = Requirements(true) }, Json));
        Assert.Equal(30, again.Rediscovery!.MatchingEligibleTracks);
    }

    [Fact]
    public async Task Unreadable_history_returns_the_ordinary_set_with_a_safe_message()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client("broken");
        await Seed(factory, "broken", 30);
        var first = await Data<SetResponse>(await Generate(client, Requirements(false)));
        await using (var db = factory.OwnerContext("broken"))
        {
            var version = (await db.Sets.Include(s => s.Versions).SingleAsync(s => s.Id == first.Id)).Versions.Single();
            version.PlanJson = "{ secret-not-json";
            await db.SaveChangesAsync();
        }
        var response = await Generate(client, Requirements(true));
        var set = await Data<SetResponse>(response);
        Assert.Equal(RediscoveryStatusType.NotApplied, set.Rediscovery!.Status);
        Assert.Equal(RediscoveryReasonType.UnreadableHistory, set.Rediscovery.Reason);
        Assert.Equal(first.Tracks.Select(t => t.TrackId), set.Tracks.Select(t => t.TrackId));
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret-not-json", body);
        Assert.DoesNotContain(first.Id.ToString(), body);
    }

    [Fact]
    public async Task Owners_do_not_affect_each_others_history_including_background_jobs()
    {
        using var factory = new ApiFactory();
        using var alpha = factory.Client("alpha");
        using var beta = factory.Client("beta");
        await Seed(factory, "alpha", 30);
        await Seed(factory, "beta", 30, firstId: 100);
        for (int i = 0; i < 3; i++) await Data<SetResponse>(await Generate(beta, Requirements(false)));
        var journeys = await Data<SetJourneysResponse>(await alpha.PostAsJsonAsync("/api/v1/sets/journeys", Requirements(true), Json));
        Assert.All(journeys.Drafts, d => Assert.Equal(30, d.Rediscovery!.MatchingEligibleTracks));

        var submitted = await alpha.PostAsJsonAsync("/api/v1/set-generation-jobs", new CreateSetGenerationJobRequest { Name = "job", Requirements = Requirements(true) }, Json);
        Assert.True(submitted.IsSuccessStatusCode, await submitted.Content.ReadAsStringAsync());
        using (var scope = factory.Services.CreateScope())
        {
            var claim = (await scope.ServiceProvider.GetRequiredService<IJobClaimRepository>().ClaimNext(DateTimeOffset.UtcNow, CancellationToken.None))!;
            using var worker = factory.Services.CreateScope();
            worker.ServiceProvider.GetRequiredService<JobOwnerContext>().SetForWorker(claim.OwnerKey);
            await worker.ServiceProvider.GetRequiredService<ISetGenerationJobProcessor>().Process(claim.Id, claim.Attempt, CancellationToken.None);
        }
        await using var db = factory.OwnerContext("alpha");
        var plan = JsonSerializer.Deserialize<SetPlan>((await db.Sets.Include(s => s.Versions).SingleAsync()).Versions.Single().PlanJson)!;
        Assert.Equal(30, plan.Rediscovery!.MatchingEligibleTracks);
    }

    [Theory]
    [InlineData("""{"categories":[]}""")]
    [InlineData("""{"categories":["neverUsed","neverUsed"]}""")]
    [InlineData("""{"categories":["played"]}""")]
    [InlineData("""{"categories":["neverUsed"],"forgottenDays":6}""")]
    [InlineData("""{"categories":["neverUsed"],"recentImportDays":0}""")]
    [InlineData("""{"categories":["neverUsed"],"margin":0.5}""")]
    public async Task Invalid_preferences_are_rejected(string rediscovery)
    {
        using var factory = new ApiFactory();
        using var client = factory.Client("invalid");
        var response = await client.PostAsync("/api/v1/sets/journeys",
            new StringContent($$"""{"durationSeconds":1500,"rediscovery":{{rediscovery}}}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_capability_is_advertised()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client("capability");
        Assert.Contains("rediscovery", (await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"))).EnabledFeatures);
    }

    [Fact]
    public void Resolving_an_energy_profile_keeps_the_preference()
    {
        var request = Requirements(true);
        var resolved = Application.ContractMapping.WithEnergyPoints(request, [new(0, 3), new(1, 8)]);
        Assert.Same(request.Rediscovery, resolved.Rediscovery);
    }

    [Fact]
    public void Stored_plans_with_the_new_members_still_read_with_the_previous_shape()
    {
        var plan = new SetPlan(new(600, 100, 150, null, null, null, EnergyCurve.Wave, SetMode.Planning, "HU", [])
        { Rediscovery = new([RediscoveryCategory.NeverUsed], InsightScope.Eligible, 90, 30) }, [], [])
        { Rediscovery = new(RediscoveryStatus.Applied, null, 1, 1, 80, 81) };
        var old = JsonSerializer.Deserialize<PreviousPlan>(JsonSerializer.Serialize(plan))!;
        Assert.Equal(600, old.Requirements.DurationSeconds);
    }

    private sealed record PreviousRequirements(int DurationSeconds);
    private sealed record PreviousPlan(PreviousRequirements Requirements);
}
