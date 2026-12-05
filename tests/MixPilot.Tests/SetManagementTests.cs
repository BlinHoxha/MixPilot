using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using Framework.Contracts.Pagination;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MixPilot.Contracts;
using MixPilot.Domain;
using MixPilot.Infrastructure.Persistence.Repositories;

namespace MixPilot.Tests;

public sealed class SetManagementTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<CommonResult<T>>(body, Json)!.Data!;
    }

    private static async Task<TrackResponse> CreateTrack(HttpClient client, string title = "Demo track") =>
        await Data<TrackResponse>(await client.PostAsJsonAsync("/api/v1/tracks", new CreateTrackRequest
        { Artist = "DJ", Title = title, DurationSeconds = 300, Bpm = 128, Energy = 5, Genre = "Tech House", AuthorizationConfirmed = true }, Json));

    private static async Task<SetResponse> CreateSet(HttpClient client) =>
        await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
        { Name = "Demo", Requirements = new() { DurationSeconds = 300 } }, Json));

    [Fact]
    public async Task Eligibility_is_owner_scoped_read_only_validated_and_explains_sync_failures()
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        using var other = factory.Client(Guid.NewGuid().ToString());
        using var anonymous = factory.Client();
        await CreateTrack(client);
        await CreateTrack(other, "Other owner's track");
        var set = await CreateSet(client);
        var before = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}"));
        var request = new SetRequirementsRequest { DurationSeconds = 300, MinBpm = 126, MaxBpm = 133, Genre = "Tech House", Mood = "Deep", HasVocals = false };
        var diagnostics = await Data<SetEligibilityResponse>(await client.PostAsJsonAsync("/api/v1/sets/eligibility", request, Json));
        Assert.Equal(1, diagnostics.LibraryCount);
        Assert.Equal(0, diagnostics.EligibleCount);
        Assert.Equal("mood", diagnostics.BlockingFilter);
        Assert.Equal(new[] { 1, 1, 1, 1, 0, 0 }, diagnostics.Steps.Select(s => s.RemainingCount));
        Assert.Equal("Mood 'Deep'", diagnostics.Steps[4].Description);
        foreach (var response in new[]
        {
            await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest { Name = "Blocked", Requirements = request }, Json),
            await client.PostAsJsonAsync($"/api/v1/sets/{set.Id}/regenerate", new RegenerateSetRequest { ExpectedRevision = set.Revision, Requirements = request }, Json)
        })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal("no_eligible_tracks", problem["code"]!.GetValue<string>());
            Assert.Contains("Mood 'Deep' (1 before)", problem["detail"]!.GetValue<string>());
        }
        var open = await Data<SetEligibilityResponse>(await client.PostAsJsonAsync("/api/v1/sets/eligibility", new SetRequirementsRequest(), Json));
        Assert.Equal(1, open.EligibleCount);
        Assert.Null(open.BlockingFilter);
        Assert.Equal(new[] { "metadata", "rights", "bpm" }, open.Steps.Select(s => s.Filter));
        var after = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}"));
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Single(await Data<SetVersionResponse[]>(await client.GetAsync($"/api/v1/sets/{set.Id}/versions")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/sets/eligibility", request, Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/sets/eligibility", new SetRequirementsRequest { MinBpm = 140, MaxBpm = 120 }, Json)).StatusCode);
        var capabilities = await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"));
        Assert.Contains("setEligibility", capabilities.EnabledFeatures);
        Assert.Contains("setDeletion", capabilities.EnabledFeatures);
    }

    [Fact]
    public async Task Eligibility_retains_the_catalog_limit()
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await using (var db = factory.OwnerContext(owner))
        {
            db.Tracks.AddRange(Enumerable.Range(1, 5001).Select(i => new Track { Id = Guid.NewGuid(), Title = $"Track {i}" }));
            await db.SaveChangesAsync();
        }
        var response = await client.PostAsJsonAsync("/api/v1/sets/eligibility", new SetRequirementsRequest(), Json);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("library_limit", (await response.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Delete_is_revisioned_owner_scoped_and_removes_versions_and_only_the_owners_job_links()
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        var otherOwner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        using var other = factory.Client(otherOwner);
        using var anonymous = factory.Client();
        await CreateTrack(client);
        var set = await CreateSet(client);
        var root = $"/api/v1/sets/{set.Id}";
        var edited = await Data<SetResponse>(await client.PutAsJsonAsync($"{root}/tracks", new EditSetRequest
        { ExpectedRevision = set.Revision, OrderedTrackIds = set.Tracks.Select(t => t.TrackId).ToArray() }));
        var job = new SetGenerationJob { Name = "Finished", Status = "succeeded", ResultSetId = set.Id };
        var otherJob = new SetGenerationJob { Name = "Other job", Status = "succeeded", ResultSetId = set.Id };
        await using (var db = factory.OwnerContext(owner))
        {
            db.SetGenerationJobs.Add(job);
            await db.SaveChangesAsync();
        }
        // Even an unrelated owner's malformed/stale pointer must remain outside this operation.
        await using (var db = factory.OwnerContext(otherOwner))
        {
            db.SetGenerationJobs.Add(otherJob);
            await db.SaveChangesAsync();
        }
        var stale = await client.DeleteAsync($"{root}?expectedRevision={set.Revision}");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("revision_conflict", (await stale.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"{root}?expectedRevision={edited.Revision}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync($"{root}?expectedRevision={edited.Revision}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/sets/{Guid.NewGuid()}?expectedRevision=1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync($"{root}?expectedRevision=0")).StatusCode);
        Assert.Equal(2, (await Data<SetVersionResponse[]>(await client.GetAsync($"{root}/versions"))).Length);
        Assert.Equal(set.Id, (await Data<SetGenerationJobResponse>(await client.GetAsync($"/api/v1/jobs/{job.Id}"))).ResultSetId);

        var deleted = await client.DeleteAsync($"{root}?expectedRevision={edited.Revision}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal("", await deleted.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(root)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{root}/versions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{root}?expectedRevision={edited.Revision}")).StatusCode);
        Assert.Null((await Data<SetGenerationJobResponse>(await client.GetAsync($"/api/v1/jobs/{job.Id}"))).ResultSetId);
        Assert.All((await Data<PageResponse<SetGenerationJobResponse>>(await client.GetAsync("/api/v1/jobs"))).Items, j => Assert.Null(j.ResultSetId));
        Assert.Equal(set.Id, (await Data<SetGenerationJobResponse>(await other.GetAsync($"/api/v1/jobs/{otherJob.Id}"))).ResultSetId);
        await using var verify = factory.OwnerContext(owner);
        Assert.Empty(await verify.Set<SetVersion>().Where(v => v.SetId == set.Id).ToArrayAsync());
        Assert.Empty(await verify.Sets.ToArrayAsync());
        Assert.Single(await verify.Tracks.ToArrayAsync());
    }

    [Fact]
    public async Task Concurrent_revision_failure_rolls_back_job_link_cleanup_and_version_deletion()
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await CreateTrack(client);
        var set = await CreateSet(client);
        var job = new SetGenerationJob { Name = "Finished", Status = "succeeded", ResultSetId = set.Id };
        await using var stale = factory.OwnerContext(owner);
        stale.SetGenerationJobs.Add(job);
        await stale.SaveChangesAsync();
        var entity = await stale.Sets.Include(s => s.Versions).SingleAsync(s => s.Id == set.Id);
        await Data<SetResponse>(await client.PutAsJsonAsync($"/api/v1/sets/{set.Id}/tracks", new EditSetRequest
        { ExpectedRevision = set.Revision, OrderedTrackIds = set.Tracks.Select(t => t.TrackId).ToArray() }));
        var repository = new SetRepository(stale, NullLogger<SetRepository>.Instance);
        var error = await Assert.ThrowsAsync<RuleViolation>(() => repository.DeleteWithJobLinks(entity, CancellationToken.None));
        Assert.Equal("revision_conflict", error.Code);
        await using var verify = factory.OwnerContext(owner);
        Assert.Equal(set.Id, (await verify.SetGenerationJobs.SingleAsync(j => j.Id == job.Id)).ResultSetId);
        Assert.Equal(set.Revision + 1, (await verify.Sets.SingleAsync()).Revision);
        Assert.Equal(2, await verify.Set<SetVersion>().CountAsync(v => v.SetId == set.Id));
    }
}
