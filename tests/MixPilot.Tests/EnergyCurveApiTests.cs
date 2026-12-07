using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MixPilot.Api;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class EnergyCurveApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private const string Owner = "energy-curves-owner";
    private static EnergyPointRequest[] Peak => [new(0, 4), new(0.5, 9), new(1, 4)];
    private static SetRequirementsRequest Requirements(EnergyPointRequest[]? points) => new()
    { DurationSeconds = 1200, EnergyCurve = EnergyCurveType.Wave, EnergyTargets = points };

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<CommonResult<T>>(body, Json)!.Data!;
    }

    private static async Task Seed(ApiFactory factory)
    {
        await using var db = factory.OwnerContext(Owner);
        db.Tracks.AddRange(Enumerable.Range(1, 12).Select(i => new Track
        {
            Id = new Guid(i, 0, 0, new byte[8]), Artist = $"Artist {i}", Title = $"Track {i}",
            DurationSeconds = 300, Bpm = 124, MusicalKey = "8A", Energy = 1 + (i - 1) % 10,
            Rights = new() { CanReference = true }
        }));
        await db.SaveChangesAsync();
    }

    public static IEnumerable<object[]> InvalidPoints()
    {
        yield return [Array.Empty<EnergyPointRequest>()];
        yield return [new EnergyPointRequest[] { new(0, 5) }];
        yield return [Enumerable.Range(0, 13).Select(i => new EnergyPointRequest(Math.Round(i / 12.0, 2), 5)).ToArray()];
        yield return [new EnergyPointRequest[] { new(0, 5), new(0, 6), new(1, 7) }];
        yield return [new EnergyPointRequest[] { new(0, 5), new(0.6, 6), new(0.5, 7), new(1, 5) }];
        yield return [new EnergyPointRequest[] { new(0.01, 5), new(1, 6) }];
        yield return [new EnergyPointRequest[] { new(0, 5), new(0.99, 6) }];
        yield return [new EnergyPointRequest[] { new(0, 0.99), new(1, 6) }];
        yield return [new EnergyPointRequest[] { new(0, 5), new(1, 10.01) }];
        yield return [new EnergyPointRequest[] { new(0, 5), new(1.01, 6), new(1, 5) }];
        yield return [new EnergyPointRequest[] { new(0, 5), new(0.001, 6), new(1, 5) }];
        yield return [new EnergyPointRequest[] { new(0, 5.001), new(1, 6) }];
        yield return [new EnergyPointRequest[] { null!, new(1, 6) }];
    }

    [Theory]
    [MemberData(nameof(InvalidPoints))]
    public async Task Invalid_points_return_validation_failed_for_every_requirements_endpoint(EnergyPointRequest[] points)
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await Seed(factory);
        var original = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate",
            new GenerateSetRequest { Name = "Baseline", Requirements = Requirements(null) }, Json));
        var requirements = Requirements(points);
        var requests = new (string Route, object Body)[]
        {
            ("/api/v1/sets/eligibility", requirements),
            ("/api/v1/sets/journeys", requirements),
            ("/api/v1/sets/generate", new GenerateSetRequest { Name = "Invalid", Requirements = requirements }),
            ($"/api/v1/sets/{original.Id}/regenerate", new RegenerateSetRequest
                { ExpectedRevision = original.Revision, Requirements = requirements }),
            ("/api/v1/set-generation-jobs", new CreateSetGenerationJobRequest { Name = "Invalid job", Requirements = requirements })
        };
        foreach (var (route, body) in requests)
        {
            using var response = await client.PostAsJsonAsync(route, body, Json);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("validation_failed", json["code"]!.GetValue<string>());
        }
        await using var db = factory.OwnerContext(Owner);
        Assert.Single(await db.Sets.ToArrayAsync());
        Assert.Single(await db.Set<SetVersion>().ToArrayAsync());
        Assert.Empty(await db.Set<SetGenerationJob>().ToArrayAsync());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(12)]
    public async Task Boundary_counts_accept_two_decimal_values_without_rounding_them(int count)
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await Seed(factory);
        var points = Enumerable.Range(0, count).Select(i => new EnergyPointRequest(Math.Round(i / (double)(count - 1), 2),
            i == 0 ? 1 : i == count - 1 ? 10 : 4.29)).ToArray();
        var set = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate",
            new GenerateSetRequest { Name = "Boundary", Requirements = Requirements(points) }, Json));
        Assert.Equal(points, set.Requirements.EnergyTargets);
        var saved = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}"));
        Assert.Equal(points, saved.Requirements.EnergyTargets);
    }

    [Fact]
    public async Task Custom_journey_flows_through_health_preview_eligibility_regeneration_and_saved_versions()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await Seed(factory);
        var requirements = Requirements(Peak);
        var set = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate",
            new GenerateSetRequest { Name = "Peak in the middle", Requirements = requirements }, Json));
        Assert.Equal(Peak, set.Requirements.EnergyTargets);
        Assert.Equal(EnergyCurveType.Wave, set.Requirements.EnergyCurve);
        var health = await Data<SetHealthResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}/health"));
        Assert.Equal(new[] { 4.0, 6.5, 9.0, 6.5 }, health.Tracks.Select(t => t.TargetEnergy));
        Assert.StartsWith("Follows custom journey;", Assert.Single(health.SubScores, s => s.Name == "energy").Explanation);
        var journeys = await Data<SetJourneysResponse>(await client.PostAsJsonAsync("/api/v1/sets/journeys", requirements, Json));
        Assert.Equal(set.Tracks.Select(t => t.TrackId), journeys.Drafts[0].Tracks.Select(t => t.TrackId));
        Assert.All(journeys.Drafts, d => Assert.StartsWith("Follows custom journey;",
            Assert.Single(d.SubScores, s => s.Name == "energy").Explanation));
        var eligibility = await Data<SetEligibilityResponse>(await client.PostAsJsonAsync("/api/v1/sets/eligibility", requirements, Json));
        var regularEligibility = await Data<SetEligibilityResponse>(await client.PostAsJsonAsync("/api/v1/sets/eligibility", Requirements(null), Json));
        Assert.Equal(regularEligibility.EligibleCount, eligibility.EligibleCount);
        Assert.Equal(regularEligibility.Steps, eligibility.Steps);
        var changed = Requirements([new(0, 2.25), new(1, 5.75)]);
        var regenerated = await Data<SetResponse>(await client.PostAsJsonAsync($"/api/v1/sets/{set.Id}/regenerate",
            new RegenerateSetRequest { ExpectedRevision = set.Revision, Requirements = changed }, Json));
        Assert.Equal(changed.EnergyTargets, regenerated.Requirements.EnergyTargets);
        var previous = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}/versions/1"));
        Assert.Equal(Peak, previous.Requirements.EnergyTargets);
        var backToPreset = await Data<SetResponse>(await client.PostAsJsonAsync($"/api/v1/sets/{set.Id}/regenerate",
            new RegenerateSetRequest { ExpectedRevision = regenerated.Revision, Requirements = Requirements(null) }, Json));
        Assert.Null(backToPreset.Requirements.EnergyTargets);
    }

    [Fact]
    public async Task Jobs_persist_points_in_existing_json_and_resulting_set()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await Seed(factory);
        var submitted = await Data<SetGenerationJobResponse>(await client.PostAsJsonAsync("/api/v1/set-generation-jobs",
            new CreateSetGenerationJobRequest { Name = "Custom job", Requirements = Requirements(Peak) }, Json));
        await using (var db = factory.OwnerContext(Owner))
        {
            var job = await db.Set<SetGenerationJob>().SingleAsync(j => j.Id == submitted.Id);
            Assert.Equal(Peak, JsonSerializer.Deserialize<SetRequirementsRequest>(job.RequirementsJson!, Json)!.EnergyTargets);
        }
        JobClaim claim;
        await using (var scope = factory.Services.CreateAsyncScope())
            claim = (await scope.ServiceProvider.GetRequiredService<IJobClaimRepository>()
                .ClaimNext(DateTimeOffset.UtcNow, CancellationToken.None))!;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<JobOwnerContext>().SetForWorker(claim.OwnerKey);
            await scope.ServiceProvider.GetRequiredService<ISetGenerationJobProcessor>()
                .Process(claim.Id, claim.Attempt, CancellationToken.None);
        }
        var finished = await Data<SetGenerationJobResponse>(await client.GetAsync($"/api/v1/jobs/{submitted.Id}"));
        Assert.Equal("succeeded", finished.Status);
        var set = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{finished.ResultSetId}"));
        Assert.Equal(Peak, set.Requirements.EnergyTargets);
        await using (var db = factory.OwnerContext(Owner))
        {
            var version = await db.Set<SetVersion>().SingleAsync(v => v.SetId == set.Id);
            var plan = JsonSerializer.Deserialize<SetPlan>(version.PlanJson)!;
            Assert.Equal(Peak.Select(p => new EnergyPoint(p.At, p.Energy)), plan.Requirements.EnergyTargets);
        }
    }

    [Fact]
    public async Task Presets_are_identical_for_owners_and_capability_is_advertised()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        using var other = factory.Client("energy-curves-other");
        var first = await Data<EnergyCurvePresetResponse[]>(await client.GetAsync("/api/v1/energy-curves/presets"));
        var second = await Data<EnergyCurvePresetResponse[]>(await other.GetAsync("/api/v1/energy-curves/presets"));
        Assert.Equal(5, first.Length);
        Assert.Equal(JsonSerializer.Serialize(first, Json), JsonSerializer.Serialize(second, Json));
        Assert.Equal(Enum.GetValues<EnergyCurveType>(), first.Select(p => p.Curve));
        Assert.Equal(4, first.Count(p => p.Exact));
        Assert.Equal(12, Assert.Single(first, p => !p.Exact).Points.Count);
        foreach (var (expected, actual) in EnergyCurvePresets.All().Zip(first))
        {
            Assert.Equal(expected.Label, actual.Label);
            Assert.Equal(expected.Points.Select(p => new EnergyPointRequest(p.At, p.Energy)), actual.Points);
        }
        var capabilities = await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"));
        Assert.Contains("customEnergyCurves", capabilities.EnabledFeatures);
        using var anonymous = factory.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/energy-curves/presets")).StatusCode);
    }
}
