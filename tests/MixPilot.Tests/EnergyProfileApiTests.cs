using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using Framework.Contracts.Pagination;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MixPilot.Api;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class EnergyProfileApiTests
{
    private const string Root = "/api/v1/energy-profiles";
    private const string Owner = "profiles-owner";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private static EnergyPointRequest[] Points => [new(0, 4), new(0.5, 9), new(1, 4)];
    private static SaveEnergyProfileRequest Save(string name, int revision = 0, EnergyPointRequest[]? points = null) =>
        new() { Name = name, Points = points ?? Points, ExpectedRevision = revision };
    private static SetRequirementsRequest Requirements(Guid? id = null, EnergyPointRequest[]? points = null) =>
        new() { DurationSeconds = 1200, EnergyProfileId = id, EnergyTargets = points };
    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
            return JsonSerializer.Deserialize<CommonResult<T>>(body, Json)!.Data!;
        }
    }
    private static async Task Error(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(code, body["code"]!.GetValue<string>());
        }
    }
    private static async Task Seed(ApiFactory factory, string owner = Owner)
    {
        await using var db = factory.OwnerContext(owner);
        db.Tracks.AddRange(Enumerable.Range(1, 12).Select(i => new Track
        {
            Id = new Guid(i, 0, 0, new byte[8]), Artist = $"Artist {i}", Title = $"Track {i}",
            DurationSeconds = 300, Bpm = 124, MusicalKey = "8A", Energy = 1 + (i - 1) % 10,
            Rights = new() { CanReference = true }
        }));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Crud_names_revisions_duplicates_and_idempotency()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        var create = await client.PostAsJsonAsync(Root, Save("  Peak  "), Json);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.NotNull(create.Headers.Location);
        var first = await Data<EnergyProfileResponse>(create);
        Assert.Equal("Peak", first.Name);
        Assert.Equal(1, first.Revision);
        Assert.Equal(Points, first.Points);
        var fetched = await Data<EnergyProfileResponse>(await client.GetAsync($"{Root}/{first.Id}"));
        Assert.Equal(first.Id, fetched.Id);
        await Error(await client.PostAsJsonAsync(Root, Save("peak"), Json), HttpStatusCode.Conflict, "energy_profile_name_conflict");
        await Error(await client.PostAsJsonAsync(Root, Save("Other", -1), Json), HttpStatusCode.Conflict, "revision_conflict");
        var renamed = await Data<EnergyProfileResponse>(await client.PutAsJsonAsync($"{Root}/{first.Id}", Save("PEAK", 1), Json));
        Assert.Equal(2, renamed.Revision);
        Assert.Equal("PEAK", renamed.Name);
        await Error(await client.PutAsJsonAsync($"{Root}/{first.Id}", Save("Stale", 1), Json), HttpStatusCode.Conflict, "revision_conflict");
        await Error(await client.DeleteAsync($"{Root}/{first.Id}?expectedRevision=1"), HttpStatusCode.Conflict, "revision_conflict");
        var second = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync(Root, Save("Other"), Json));
        await Error(await client.PutAsJsonAsync($"{Root}/{second.Id}", Save("peak", 1), Json), HttpStatusCode.Conflict, "energy_profile_name_conflict");
        await Error(await client.PostAsJsonAsync($"{Root}/{first.Id}/duplicate", new DuplicateEnergyProfileRequest { Name = "other" }, Json),
            HttpStatusCode.Conflict, "energy_profile_name_conflict");
        client.DefaultRequestHeaders.Add("Idempotency-Key", "duplicate-once");
        var copy = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync($"{Root}/{first.Id}/duplicate", new DuplicateEnergyProfileRequest { Name = "Copy" }, Json));
        var replay = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync($"{Root}/{first.Id}/duplicate", new DuplicateEnergyProfileRequest { Name = "Copy" }, Json));
        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        Assert.Equal(copy.Id, replay.Id);
        Assert.NotEqual(first.Id, copy.Id);
        Assert.Equal(1, copy.Revision);
        Assert.Equal(first.Points, copy.Points);
        var changed = await Data<EnergyProfileResponse>(await client.PutAsJsonAsync($"{Root}/{first.Id}", Save("PEAK", 2, [new(0, 2), new(1, 7)]), Json));
        Assert.Equal(3, changed.Revision);
        Assert.Equal(Points, (await Data<EnergyProfileResponse>(await client.GetAsync($"{Root}/{copy.Id}"))).Points);
        client.DefaultRequestHeaders.Add("Idempotency-Key", "create-once");
        var once = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync(Root, Save("Once"), Json));
        var twice = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync(Root, Save("Once"), Json));
        Assert.Equal(once.Id, twice.Id);
        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Root}/{first.Id}?expectedRevision=3")).StatusCode);
        await Error(await client.GetAsync($"{Root}/{first.Id}"), HttpStatusCode.NotFound, "not_found");
        Assert.Equal(3, (await Data<PageResponse<EnergyProfileResponse>>(await client.GetAsync(Root))).TotalCount);
        var capabilities = await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"));
        Assert.Contains("energyProfiles", capabilities.EnabledFeatures);
        using var anonymous = factory.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Root)).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Bad\nName")]
    [InlineData("Bad\tName")]
    [InlineData("Bad\u0000Name")]
    [InlineData("long")]
    public async Task Name_validation_applies_to_create_update_and_duplicate(string name)
    {
        if (name == "long") name = new string('x', 101);
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        var profile = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync(Root, Save("Valid"), Json));
        await Error(await client.PostAsJsonAsync(Root, Save(name), Json), HttpStatusCode.BadRequest, "validation_failed");
        await Error(await client.PutAsJsonAsync($"{Root}/{profile.Id}", Save(name, 1), Json), HttpStatusCode.BadRequest, "validation_failed");
        await Error(await client.PostAsJsonAsync($"{Root}/{profile.Id}/duplicate", new DuplicateEnergyProfileRequest { Name = name }, Json),
            HttpStatusCode.BadRequest, "validation_failed");
    }

    [Theory]
    [MemberData(nameof(EnergyCurveApiTests.InvalidPoints), MemberType = typeof(EnergyCurveApiTests))]
    public async Task Shared_points_validation_preserves_rules_and_names_the_profile_field(EnergyPointRequest[] points)
    {
        var requirements = Requirements(points: points);
        var profile = Save("Invalid", points: points);
        var setErrors = requirements.Validate(new ValidationContext(requirements)).ToArray();
        var profileErrors = profile.Validate(new ValidationContext(profile)).ToArray();
        var expectedSetMessage = points.Length is < 2 or > 12
            ? "EnergyTargets must contain 2 to 12 points."
            : "EnergyTargets must have increasing positions from 0 to 1 and energy from 1 to 10, with at most 2 decimals.";
        Assert.NotEmpty(setErrors);
        Assert.All(setErrors, error =>
        {
            Assert.Equal(expectedSetMessage, error.ErrorMessage);
            Assert.Equal(new[] { "EnergyTargets" }, error.MemberNames);
        });
        Assert.Equal(setErrors.Length, profileErrors.Length);
        Assert.Equal(setErrors.Select(error => error.ErrorMessage!.Replace("EnergyTargets", "Points")),
            profileErrors.Select(error => error.ErrorMessage));
        Assert.All(profileErrors, error => Assert.Equal(new[] { "Points" }, error.MemberNames));
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        var original = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync(Root, Save("Valid"), Json));
        await Error(await client.PostAsJsonAsync(Root, profile, Json), HttpStatusCode.BadRequest, "validation_failed");
        await Error(await client.PutAsJsonAsync($"{Root}/{original.Id}", Save("Valid", 1, points), Json), HttpStatusCode.BadRequest, "validation_failed");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(12)]
    public async Task Boundary_points_and_trimmed_name_length_are_accepted(int count)
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        var points = Enumerable.Range(0, count).Select(i => new EnergyPointRequest(Math.Round(i / (double)(count - 1), 2),
            i == 0 ? 1 : i == count - 1 ? 10 : 4.29)).ToArray();
        var profile = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync(Root, Save(" " + new string('x', 100) + " ", points: points), Json));
        Assert.Equal(100, profile.Name.Length);
        Assert.Equal(points, profile.Points);
    }

    [Fact]
    public async Task Paging_is_bounded_deterministic_and_owner_scoped()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await using (var db = factory.OwnerContext(Owner))
        {
            db.EnergyProfiles.AddRange(Enumerable.Range(1, 5).Reverse().Select(i => new EnergyProfile
            { Id = new Guid(i, 0, 0, new byte[8]), Name = $"Profile {i}", Points = [new(0, 1), new(1, 10)], CreatedAt = DateTimeOffset.UnixEpoch }));
            await db.SaveChangesAsync();
        }
        var page = await Data<PageResponse<EnergyProfileResponse>>(await client.GetAsync(Root + "?pageNumber=2&pageSize=2"));
        Assert.Equal(5, page.TotalCount);
        Assert.Equal(new[] { 3, 4 }.Select(i => new Guid(i, 0, 0, new byte[8])), page.Items.Select(p => p.Id));
        Assert.Equal(20, (await Data<PageResponse<EnergyProfileResponse>>(await client.GetAsync(Root))).PageSize);
        foreach (var query in new[] { "pageSize=0", "pageSize=101", "pageNumber=0" })
            await Error(await client.GetAsync(Root + "?" + query), HttpStatusCode.BadRequest, "validation_failed");
        using var other = factory.Client("other");
        Assert.Empty((await Data<PageResponse<EnergyProfileResponse>>(await other.GetAsync(Root))).Items);
    }

    [Fact]
    public async Task Missing_and_foreign_profiles_are_hidden_for_every_operation_and_generation_entry()
    {
        using var factory = new ApiFactory();
        using var owner = factory.Client(Owner);
        using var other = factory.Client("other");
        await Seed(factory, "other");
        var profile = await Data<EnergyProfileResponse>(await owner.PostAsJsonAsync(Root, Save("Same name"), Json));
        await Data<EnergyProfileResponse>(await other.PostAsJsonAsync(Root, Save("same NAME"), Json));
        var set = await Data<SetResponse>(await other.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest { Name = "Other set", Requirements = Requirements() }, Json));
        foreach (var id in new[] { profile.Id, Guid.Parse("ffffffff-0000-0000-0000-000000000001") })
        {
            await Error(await other.GetAsync($"{Root}/{id}"), HttpStatusCode.NotFound, "not_found");
            await Error(await other.PutAsJsonAsync($"{Root}/{id}", Save("Change", 1), Json), HttpStatusCode.NotFound, "not_found");
            await Error(await other.PostAsJsonAsync($"{Root}/{id}/duplicate", new DuplicateEnergyProfileRequest { Name = "Copy" }, Json), HttpStatusCode.NotFound, "not_found");
            await Error(await other.DeleteAsync($"{Root}/{id}?expectedRevision=1"), HttpStatusCode.NotFound, "not_found");
            foreach (var (route, body) in EntryRequests(Requirements(id), set))
                await Error(await other.PostAsJsonAsync(route, body, Json), HttpStatusCode.NotFound, "not_found");
        }
        foreach (var (route, body) in EntryRequests(Requirements(profile.Id, Points), set))
            await Error(await other.PostAsJsonAsync(route, body, Json), HttpStatusCode.BadRequest, "validation_failed");
    }

    private static IEnumerable<(string Route, object Body)> EntryRequests(SetRequirementsRequest requirements, SetResponse set)
    {
        yield return ("/api/v1/sets/generate", new GenerateSetRequest { Name = "Generate", Requirements = requirements });
        yield return ("/api/v1/sets/journeys", requirements);
        yield return ("/api/v1/sets/eligibility", requirements);
        yield return ($"/api/v1/sets/{set.Id}/regenerate", new RegenerateSetRequest { ExpectedRevision = set.Revision, Requirements = requirements });
        yield return ("/api/v1/set-generation-jobs", new CreateSetGenerationJobRequest { Name = "Job", Requirements = requirements });
    }

    [Fact]
    public async Task Reuse_matches_explicit_points_and_saved_plans_and_jobs_survive_profile_edits_and_deletion()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await Seed(factory);
        var profile = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync(Root, Save("Peak"), Json));
        var byId = Requirements(profile.Id);
        var explicitPoints = Requirements(points: Points);
        var set = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest { Name = "Profile", Requirements = byId }, Json));
        var baseline = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest { Name = "Points", Requirements = explicitPoints }, Json));
        Assert.Null(set.Requirements.EnergyProfileId);
        Assert.Equal(Points, set.Requirements.EnergyTargets);
        Assert.Equal(JsonSerializer.Serialize(baseline.Tracks, Json), JsonSerializer.Serialize(set.Tracks, Json));
        foreach (var route in new[] { "/api/v1/sets/journeys", "/api/v1/sets/eligibility" })
        {
            var fromId = await Data<JsonElement>(await client.PostAsJsonAsync(route, byId, Json));
            var fromPoints = await Data<JsonElement>(await client.PostAsJsonAsync(route, explicitPoints, Json));
            Assert.Equal(fromPoints.GetRawText(), fromId.GetRawText());
        }
        var regenerated = await Data<SetResponse>(await client.PostAsJsonAsync($"/api/v1/sets/{set.Id}/regenerate", new RegenerateSetRequest { ExpectedRevision = 1, Requirements = byId }, Json));
        Assert.Equal(JsonSerializer.Serialize(baseline.Tracks, Json), JsonSerializer.Serialize(regenerated.Tracks, Json));
        var job = await Data<SetGenerationJobResponse>(await client.PostAsJsonAsync("/api/v1/set-generation-jobs", new CreateSetGenerationJobRequest { Name = "Snapshot job", Requirements = byId }, Json));
        string jobJson;
        string[] versions;
        await using (var db = factory.OwnerContext(Owner))
        {
            jobJson = (await db.SetGenerationJobs.SingleAsync()).RequirementsJson!;
            Assert.False(JsonNode.Parse(jobJson)!.AsObject().ContainsKey("energyProfileId"));
            Assert.Equal(Points, JsonSerializer.Deserialize<SetRequirementsRequest>(jobJson, Json)!.EnergyTargets);
            versions = await db.Set<SetVersion>().Where(v => v.SetId == set.Id).OrderBy(v => v.Number).Select(v => v.PlanJson).ToArrayAsync();
        }
        var updated = await Data<EnergyProfileResponse>(await client.PutAsJsonAsync($"{Root}/{profile.Id}", Save("Changed", 1, [new(0, 1), new(1, 2)]), Json));
        var newSet = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest { Name = "Updated points", Requirements = byId }, Json));
        Assert.Equal(updated.Points, newSet.Requirements.EnergyTargets);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Root}/{profile.Id}?expectedRevision=2")).StatusCode);
        await using (var db = factory.OwnerContext(Owner))
        {
            Assert.Equal(jobJson, (await db.SetGenerationJobs.SingleAsync()).RequirementsJson);
            Assert.Equal(versions, await db.Set<SetVersion>().Where(v => v.SetId == set.Id).OrderBy(v => v.Number).Select(v => v.PlanJson).ToArrayAsync());
        }
        JobClaim claim;
        await using (var scope = factory.Services.CreateAsyncScope())
            claim = (await scope.ServiceProvider.GetRequiredService<IJobClaimRepository>().ClaimNext(DateTimeOffset.UtcNow, default))!;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<JobOwnerContext>().SetForWorker(claim.OwnerKey);
            await scope.ServiceProvider.GetRequiredService<ISetGenerationJobProcessor>().Process(claim.Id, claim.Attempt, default);
        }
        var finished = await Data<SetGenerationJobResponse>(await client.GetAsync($"/api/v1/jobs/{job.Id}"));
        Assert.Equal("succeeded", finished.Status);
        var result = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{finished.ResultSetId}"));
        Assert.Equal(Points, result.Requirements.EnergyTargets);
        Assert.Equal(JsonSerializer.Serialize(baseline.Tracks, Json), JsonSerializer.Serialize(result.Tracks, Json));
    }
}
