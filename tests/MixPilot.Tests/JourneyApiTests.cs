using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using Microsoft.EntityFrameworkCore;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class JourneyApiTests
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
            Id = new Guid(i, 0, 0, new byte[8]), Artist = $"Artist {i}", Title = $"Track {i}",
            DurationSeconds = 300, Bpm = 128, MusicalKey = "8A", Energy = 3 + (i - 1) % 6,
            Genre = "House", Rights = new() { CanReference = true }
        }));
        await db.SaveChangesAsync();
    }
    private static Guid[] Ids(SetJourneyResponse draft) => draft.Tracks.Select(t => t.TrackId).ToArray();

    [Fact]
    public async Task Preview_is_read_only_and_every_variant_saves_the_same_tracks_mapping_and_health()
    {
        using var factory = new ApiFactory();
        string owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await Seed(factory, owner, 40);
        var requirements = new SetRequirementsRequest { DurationSeconds = 2100, Genre = "House" };
        var preview = await Data<SetJourneysResponse>(await client.PostAsJsonAsync("/api/v1/sets/journeys", requirements, Json));
        var again = await Data<SetJourneysResponse>(await client.PostAsJsonAsync("/api/v1/sets/journeys", requirements, Json));
        Assert.Equal(JsonSerializer.Serialize(preview, Json), JsonSerializer.Serialize(again, Json));
        Assert.Equal(new[] { "best", "opening", "path" }, preview.Drafts.Select(d => d.Variant));
        Assert.Equal(new[] { "Best match", "Different opening", "Different path" }, preview.Drafts.Select(d => d.Label));
        Assert.Equal(1, preview.Drafts[0].OverlapWithBest);
        Assert.NotEqual(Ids(preview.Drafts[0])[0], Ids(preview.Drafts[1])[0]);
        Assert.InRange(preview.Drafts[2].OverlapWithBest, 0, 0.6);
        await using (var db = factory.OwnerContext(owner))
        {
            Assert.Empty(await db.Sets.ToArrayAsync());
            Assert.Empty(await db.Set<SetVersion>().ToArrayAsync());
            Assert.Empty(await db.SetGenerationJobs.ToArrayAsync());
        }
        foreach (var draft in preview.Drafts)
        {
            Assert.Equal(2100, draft.DurationSeconds);
            Assert.NotEmpty(draft.Description);
            Assert.NotNull(draft.HealthScore);
            Assert.NotNull(draft.HealthGrade);
            Assert.Equal(new[] { "harmonic", "energy", "bpm", "diversity" }, draft.SubScores.Select(s => s.Name));
            double overlap = Ids(draft).Intersect(Ids(preview.Drafts[0])).Count() /
                (double)Math.Max(draft.Tracks.Count, preview.Drafts[0].Tracks.Count);
            Assert.Equal(Math.Round(overlap, 2), draft.OverlapWithBest);
            var saved = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
            { Name = draft.Label, Requirements = requirements, Variant = draft.Variant }, Json));
            Assert.Equal(JsonSerializer.Serialize(draft.Tracks, Json), JsonSerializer.Serialize(saved.Tracks, Json));
            Assert.Equal(draft.DurationSeconds, saved.DurationSeconds);
            Assert.Equal(draft.Warnings, saved.Warnings);
            var health = await Data<SetHealthResponse>(await client.GetAsync($"/api/v1/sets/{saved.Id}/health"));
            Assert.Equal(draft.HealthScore, health.Score);
            Assert.Equal(draft.HealthGrade, health.Grade);
            Assert.Equal(draft.SubScores, health.SubScores);
        }
        var legacy = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new
        { name = "Legacy", requirements }, Json));
        Assert.Equal(Ids(preview.Drafts[0]), legacy.Tracks.Select(t => t.TrackId));
        Assert.Contains("setJourneys", (await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"))).EnabledFeatures);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Small_libraries_return_overlap_duplicates_and_underfill_warnings(int count)
    {
        using var factory = new ApiFactory();
        string owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await Seed(factory, owner, count);
        var result = await Data<SetJourneysResponse>(await client.PostAsJsonAsync("/api/v1/sets/journeys",
            new SetRequirementsRequest { DurationSeconds = 1800 }, Json));
        Assert.Equal(3, result.Drafts.Count);
        Assert.All(result.Drafts, d => { Assert.Equal(count, d.Tracks.Count); Assert.NotEmpty(d.Warnings); Assert.Equal(1, d.OverlapWithBest); });
        foreach (var draft in result.Drafts.Skip(1))
        {
            Assert.Contains("Shares 100% of its tracks with Best match (small library)", draft.Notes);
            var earlier = result.Drafts.TakeWhile(d => d != draft).FirstOrDefault(d => Ids(d).SequenceEqual(Ids(draft)));
            if (earlier is not null) Assert.Contains($"Same as {earlier.Label}", draft.Notes);
            else Assert.DoesNotContain(draft.Notes, n => n.StartsWith("Same as", StringComparison.Ordinal));
        }
        Assert.Contains("Same as Best match", result.Drafts[2].Notes);
        foreach (var draft in result.Drafts)
        {
            var saved = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
            { Name = draft.Label, Requirements = new() { DurationSeconds = 1800 }, Variant = draft.Variant }, Json));
            Assert.Equal(Ids(draft), saved.Tracks.Select(t => t.TrackId));
        }
    }

    [Fact]
    public async Task Journeys_use_only_the_callers_library_and_keep_generation_validation_and_failures()
    {
        using var factory = new ApiFactory();
        string owner = Guid.NewGuid().ToString(), otherOwner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        using var other = factory.Client(otherOwner);
        using var anonymous = factory.Client();
        await Seed(factory, otherOwner, 40);
        var requirements = new SetRequirementsRequest { DurationSeconds = 900 };
        var blocked = await client.PostAsJsonAsync("/api/v1/sets/journeys", requirements, Json);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        var problem = (await blocked.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("no_eligible_tracks", problem["code"]!.GetValue<string>());
        Assert.Contains("0 before", problem["detail"]!.GetValue<string>());
        Assert.Equal(3, (await Data<SetJourneysResponse>(await other.PostAsJsonAsync("/api/v1/sets/journeys", requirements, Json))).Drafts.Count);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/sets/journeys", requirements, Json)).StatusCode);
        await Seed(factory, owner, 1, firstId: 100);
        var ownPreview = await Data<SetJourneysResponse>(await client.PostAsJsonAsync("/api/v1/sets/journeys", requirements, Json));
        Assert.All(ownPreview.Drafts, d => Assert.Equal(new Guid(100, 0, 0, new byte[8]), Assert.Single(d.Tracks).TrackId));
        foreach (var invalid in new object[]
        {
            new { durationSeconds = 59 }, new { minBpm = 140, maxBpm = 120 }, new { territory = "hu" },
            new { excludedTrackIds = (Guid[]?)null }, new { energyCurve = "invalid" }, new { variant = "path" }
        })
        {
            var response = await client.PostAsJsonAsync("/api/v1/sets/journeys", invalid, Json);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("validation_failed", (await response.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        }
        foreach (var variant in new[] { "", "BEST", "unknown", " path " })
        {
            var response = await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
            { Name = "Invalid", Requirements = requirements, Variant = variant }, Json);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal("validation_failed", error["code"]!.GetValue<string>());
            Assert.Contains("Variant", error["errors"]!.ToJsonString());
        }
        foreach (var request in new[]
        {
            new SetRequirementsRequest { DurationSeconds = 900, Genre = "Missing" },
            new SetRequirementsRequest { DurationSeconds = 60 },
            new SetRequirementsRequest { DurationSeconds = 900, ExcludedTrackIds = [new Guid(100, 0, 0, new byte[8])] }
        })
        {
            var previewError = await client.PostAsJsonAsync("/api/v1/sets/journeys", request, Json);
            var saveError = await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
            { Name = "Blocked", Requirements = request }, Json);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, previewError.StatusCode);
            Assert.Equal(saveError.StatusCode, previewError.StatusCode);
            var previewProblem = (await previewError.Content.ReadFromJsonAsync<JsonObject>())!;
            var saveProblem = (await saveError.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal(saveProblem["code"]!.ToString(), previewProblem["code"]!.ToString());
            Assert.Equal(saveProblem["detail"]!.ToString(), previewProblem["detail"]!.ToString());
        }
    }

    [Fact]
    public async Task Lower_health_is_reported_without_rejecting_the_draft()
    {
        using var factory = new ApiFactory();
        string owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        await Seed(factory, owner, 40);
        await using (var db = factory.OwnerContext(owner))
        {
            var library = await db.Tracks.OrderBy(t => t.Id).ToArrayAsync();
            for (int i = 0; i < library.Length; i++)
            {
                library[i].Energy = 5;
                if (i >= 7) library[i].Artist = "Repeated artist";
            }
            await db.SaveChangesAsync();
        }
        var result = await Data<SetJourneysResponse>(await client.PostAsJsonAsync("/api/v1/sets/journeys",
            new SetRequirementsRequest { DurationSeconds = 2100 }, Json));
        int difference = result.Drafts[0].HealthScore!.Value - result.Drafts[2].HealthScore!.Value;
        Assert.True(difference > 10);
        Assert.Contains($"Scores {difference} points below Best match", result.Drafts[2].Notes);
        Assert.Equal(0, result.Drafts[2].OverlapWithBest);
    }

    [Fact]
    public async Task Openapi_documents_the_preview_and_optional_variant_without_changing_job_requests()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client("journey-schema");
        var document = JsonNode.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"))!;
        var operation = document["paths"]!["/api/v1/sets/journeys"]!["post"]!;
        Assert.Equal("Sets_Journeys", operation["operationId"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/SetJourneysResponseCommonResult",
            operation["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/SetRequirementsRequest",
            operation["requestBody"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>());
        var schemas = document["components"]!["schemas"]!;
        var draft = schemas["SetJourneyResponse"]!["properties"]!;
        Assert.Equal("#/components/schemas/SetTrackResponse", draft["tracks"]!["items"]!["$ref"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/SetHealthSubScoreResponse", draft["subScores"]!["items"]!["$ref"]!.GetValue<string>());
        Assert.True(draft["healthScore"]!["nullable"]!.GetValue<bool>());
        Assert.True(draft["healthGrade"]!["nullable"]!.GetValue<bool>());
        Assert.True(schemas["GenerateSetRequest"]!["properties"]!["variant"]!["nullable"]!.GetValue<bool>());
        Assert.DoesNotContain("variant", schemas["GenerateSetRequest"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Null(schemas["SetRequirementsRequest"]!["properties"]!["variant"]);
        Assert.Null(schemas["CreateSetGenerationJobRequest"]?["properties"]?["variant"]);
    }
}
