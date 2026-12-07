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

public sealed class VersionOriginTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<CommonResult<T>>(body, Json)!.Data!;
    }

    private static async Task Seed(ApiFactory factory, string owner)
    {
        await using var db = factory.OwnerContext(owner);
        db.Tracks.AddRange(Enumerable.Range(1, 8).Select(i => new Track
        {
            Id = new Guid(i, 0, 0, new byte[8]), Artist = $"Artist {i}", Title = $"Track {i}",
            DurationSeconds = 300, Bpm = 128, MusicalKey = "8A", Energy = i + 1,
            Rights = new() { CanReference = true }
        }));
        await db.SaveChangesAsync();
    }

    private static async Task<SetResponse> Generate(HttpClient client, string? variant = null) =>
        await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
        { Name = "Provenance", Requirements = new() { DurationSeconds = 900 }, Variant = variant }, Json));

    private static async Task AssertStored(ApiFactory factory, string owner, HttpClient client, SetResponse set)
    {
        Assert.Equal(set.Origin, (await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}/versions/{set.Version}"))).Origin);
        var versions = await Data<SetVersionResponse[]>(await client.GetAsync($"/api/v1/sets/{set.Id}/versions"));
        Assert.Equal(set.Origin, versions.Single(v => v.Version == set.Version).Origin);
        await using var db = factory.OwnerContext(owner);
        var stored = await db.Set<SetVersion>().SingleAsync(v => v.SetId == set.Id && v.Number == set.Version);
        var origin = JsonSerializer.Deserialize<SetPlan>(stored.PlanJson)!.Origin!;
        Assert.Equal(new VersionOrigin(set.Origin.Kind, set.Origin.Variant, set.Origin.Position,
            set.Origin.PredictedHealth, set.Origin.ActualHealth), origin);
    }

    [Theory]
    [InlineData(null, "generated")]
    [InlineData("best", "journey")]
    [InlineData("opening", "journey")]
    [InlineData("path", "journey")]
    public async Task Generation_records_variant_in_immutable_snapshot(string? variant, string kind)
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await Seed(factory, owner);
        var set = await Generate(client, variant);
        Assert.Equal(new VersionOriginResponse(kind, variant), set.Origin);
        await AssertStored(factory, owner, client, set);
    }

    [Fact]
    public async Task Job_generation_records_generated()
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await Seed(factory, owner);
        var submitted = await Data<SetGenerationJobResponse>(await client.PostAsJsonAsync("/api/v1/set-generation-jobs",
            new CreateSetGenerationJobRequest { Name = "Job provenance", Requirements = new() { DurationSeconds = 900 } }, Json));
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
        Assert.Equal(new VersionOriginResponse("generated"), set.Origin);
        await AssertStored(factory, owner, client, set);
    }

    [Fact]
    public async Task Regeneration_and_manual_edits_replace_origin_without_changing_earlier_versions()
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await Seed(factory, owner);
        var generated = await Generate(client, "opening");
        var root = $"/api/v1/sets/{generated.Id}";
        var regenerated = await Data<SetResponse>(await client.PostAsJsonAsync($"{root}/regenerate", new RegenerateSetRequest
        { ExpectedRevision = generated.Revision, Requirements = generated.Requirements }, Json));
        Assert.Equal(new VersionOriginResponse("regenerated"), regenerated.Origin);
        await AssertStored(factory, owner, client, regenerated);
        var edited = regenerated;
        foreach (var hint in new EditSetOriginRequest?[] { null, new() { Kind = "manual-edit" } })
        {
            edited = await Data<SetResponse>(await client.PutAsJsonAsync($"{root}/tracks", new EditSetRequest
            { ExpectedRevision = edited.Revision, OrderedTrackIds = edited.Tracks.Select(t => t.TrackId).Reverse().ToArray(), Origin = hint }, Json));
            Assert.Equal(new VersionOriginResponse("manual-edit"), edited.Origin);
            await AssertStored(factory, owner, client, edited);
        }
        await AssertStored(factory, owner, client, generated);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(0, 2)]
    [InlineData(100, 3)]
    public async Task Suggestion_hint_only_labels_selection_and_actual_health_uses_saved_metadata(int? predicted, int position)
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await Seed(factory, owner);
        var set = await Generate(client);
        var root = $"/api/v1/sets/{set.Id}";
        var alternatives = await Data<SetAlternativesResponse>(await client.GetAsync($"{root}/positions/{position}/alternatives"));
        var order = set.Tracks.Select(t => t.TrackId).ToArray();
        order[position - 1] = alternatives.Items[0].TrackId;
        var manual = await Data<SetResponse>(await client.PutAsJsonAsync($"{root}/tracks", new EditSetRequest
        { ExpectedRevision = set.Revision, OrderedTrackIds = order, LockedTrackIds = [order[^1]] }, Json));
        var selected = await Data<SetResponse>(await client.PutAsJsonAsync($"{root}/tracks", new EditSetRequest
        {
            ExpectedRevision = manual.Revision, OrderedTrackIds = order, LockedTrackIds = [order[^1]],
            Origin = new() { Kind = "suggestion-accepted", Position = position, PredictedHealth = predicted }
        }, Json));
        var health = await Data<SetHealthResponse>(await client.GetAsync($"{root}/health"));
        Assert.NotNull(health.Score);
        Assert.Equal(new VersionOriginResponse("suggestion-accepted", Position: position,
            PredictedHealth: predicted, ActualHealth: health.Score), selected.Origin);
        Assert.Equal(manual.Revision + 1, selected.Revision);
        Assert.Equal(manual.Version + 1, selected.Version);
        await using (var db = factory.OwnerContext(owner))
        {
            var versions = await db.Set<SetVersion>().Where(v => v.SetId == set.Id).ToArrayAsync();
            var before = JsonNode.Parse(versions.Single(v => v.Number == manual.Version).PlanJson)!.AsObject();
            var after = JsonNode.Parse(versions.Single(v => v.Number == selected.Version).PlanJson)!.AsObject();
            before.Remove("Origin"); after.Remove("Origin");
            Assert.True(JsonNode.DeepEquals(before, after), "Origin must not change the saved tracks, locks or requirements.");
        }
        await AssertStored(factory, owner, client, selected);
        var stale = await client.PutAsJsonAsync($"{root}/tracks", new EditSetRequest
        { ExpectedRevision = manual.Revision, OrderedTrackIds = order, Origin = new() { Kind = "suggestion-accepted", Position = order.Length } }, Json);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("revision_conflict", (await stale.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("generated", 1, null)]
    [InlineData("journey", 1, null)]
    [InlineData("regenerated", 1, null)]
    [InlineData("conversation", 1, null)]
    [InlineData("unknown", 1, null)]
    [InlineData("", 1, null)]
    [InlineData("suggestion-accepted", null, null)]
    [InlineData("suggestion-accepted", 0, null)]
    [InlineData("suggestion-accepted", -1, null)]
    [InlineData("suggestion-accepted", 3, null)]
    [InlineData("suggestion-accepted", 1, -1)]
    [InlineData("suggestion-accepted", 1, 101)]
    [InlineData("manual-edit", null, -1)]
    public async Task Invalid_hints_return_validation_failed_and_save_nothing(string kind, int? position, int? predicted)
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await Seed(factory, owner);
        var set = await Generate(client);
        // Position 3 belongs to the old plan, but is outside this shorter new order.
        var order = set.Tracks.Take(2).Select(t => t.TrackId).ToArray();
        var response = await client.PutAsJsonAsync($"/api/v1/sets/{set.Id}/tracks", new EditSetRequest
        {
            ExpectedRevision = set.Revision, OrderedTrackIds = order,
            Origin = new() { Kind = kind, Position = position, PredictedHealth = predicted }
        }, Json);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", (await response.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        var after = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}"));
        Assert.Equal(set.Revision, after.Revision);
        Assert.Equal(set.Version, after.Version);
        Assert.Equal(set.Origin, after.Origin);
        Assert.Single(await Data<SetVersionResponse[]>(await client.GetAsync($"/api/v1/sets/{set.Id}/versions")));
    }

    [Fact]
    public async Task Legacy_plan_without_origin_reads_unknown_in_detail_and_version_list()
    {
        using var factory = new ApiFactory();
        var owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await Seed(factory, owner);
        var set = await Generate(client);
        await using (var db = factory.OwnerContext(owner))
        {
            var version = await db.Set<SetVersion>().SingleAsync(v => v.SetId == set.Id);
            var legacy = JsonNode.Parse(version.PlanJson)!.AsObject();
            Assert.True(legacy.Remove("Origin"));
            version.PlanJson = legacy.ToJsonString();
            await db.SaveChangesAsync();
        }
        var detailJson = await client.GetStringAsync($"/api/v1/sets/{set.Id}");
        Assert.Equal("unknown", JsonNode.Parse(detailJson)!["data"]!["origin"]!["kind"]!.GetValue<string>());
        var detail = JsonSerializer.Deserialize<CommonResult<SetResponse>>(detailJson, Json)!.Data!;
        var historical = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}/versions/1"));
        var versions = await Data<SetVersionResponse[]>(await client.GetAsync($"/api/v1/sets/{set.Id}/versions"));
        Assert.Equal(new VersionOriginResponse("unknown"), detail.Origin);
        Assert.Equal(detail.Origin, historical.Origin);
        Assert.Equal(detail.Origin, Assert.Single(versions).Origin);
        Assert.Equal(set.Revision, detail.Revision);
        Assert.Equal(set.Version, detail.Version);
        Assert.Equal(JsonSerializer.Serialize(set.Tracks, Json), JsonSerializer.Serialize(detail.Tracks, Json));
    }
}
