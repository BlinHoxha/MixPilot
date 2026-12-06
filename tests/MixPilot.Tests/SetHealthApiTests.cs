using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using MixPilot.Contracts;

namespace MixPilot.Tests;

public sealed class SetHealthApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<CommonResult<T>>(body, Json)!.Data!;
    }

    [Fact]
    public async Task Health_reads_latest_or_explicit_snapshot_and_is_read_only_owner_scoped_and_advertised()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Guid.NewGuid().ToString());
        using var other = factory.Client(Guid.NewGuid().ToString());
        using var anonymous = factory.Client();
        var tracks = new List<TrackResponse>();
        for (int i = 0; i < 3; i++)
            tracks.Add(await Data<TrackResponse>(await client.PostAsJsonAsync("/api/v1/tracks", new CreateTrackRequest
            {
                Artist = $"Artist {i}", Title = $"Track {i}", DurationSeconds = 300,
                Bpm = 120 + i * 4, MusicalKey = $"{i + 1}A", Energy = 3 + i * 2, AuthorizationConfirmed = true
            }, Json)));
        var created = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
        { Name = "Health", Requirements = new() { DurationSeconds = 900 } }, Json));
        var root = $"/api/v1/sets/{created.Id}";
        var initial = await Data<SetHealthResponse>(await client.GetAsync($"{root}/health"));
        Assert.Equal(created.Id, initial.SetId);
        Assert.Equal(1, initial.Version);
        Assert.NotNull(initial.Score);
        Assert.NotNull(initial.Grade);
        Assert.Equal(new SetHealthWeightsResponse(35, 30, 20, 15), initial.Weights);
        Assert.Equal(new[] { "harmonic", "energy", "bpm", "diversity" }, initial.SubScores.Select(s => s.Name));
        Assert.Equal(2, initial.Transitions.Count);
        Assert.Equal(created.Tracks.Select(t => t.TrackId), initial.Tracks.Select(t => t.TrackId));
        Assert.Equal(created.Tracks.Select(t => t.Position), initial.Tracks.Select(t => t.Position));
        Assert.Equal(created.Tracks.Select(t => t.Energy), initial.Tracks.Select(t => t.Energy));
        var edited = await Data<SetResponse>(await client.PutAsJsonAsync($"{root}/tracks", new EditSetRequest
        { ExpectedRevision = created.Revision, OrderedTrackIds = created.Tracks.Select(t => t.TrackId).Reverse().ToArray() }, Json));
        var before = await Data<SetResponse>(await client.GetAsync(root));
        var latest = await Data<SetHealthResponse>(await client.GetAsync($"{root}/health"));
        Assert.Equal(2, latest.Version);
        Assert.Equal(edited.Tracks[0].TrackId, latest.Transitions[0].FromTrackId);
        Assert.Equal(edited.Tracks[1].TrackId, latest.Transitions[0].ToTrackId);
        Assert.Equal(edited.Tracks[1].Compatibility, latest.Transitions[0].Transition);
        var earlier = await Data<SetHealthResponse>(await client.GetAsync($"{root}/health?version=1"));
        Assert.Equal(JsonSerializer.Serialize(initial, Json), JsonSerializer.Serialize(earlier, Json));

        // Health must continue to use the saved metadata after the live library changes.
        var changed = tracks[0];
        await Data<TrackResponse>(await client.PutAsJsonAsync($"/api/v1/tracks/{changed.Id}", new UpdateTrackRequest
        {
            ExpectedRevision = changed.Revision, Artist = "Changed artist", Title = changed.Title,
            DurationSeconds = 600, Bpm = 180, MusicalKey = "12B", Energy = 10
        }, Json));
        var again = await Data<SetHealthResponse>(await client.GetAsync($"{root}/health"));
        Assert.Equal(JsonSerializer.Serialize(latest, Json), JsonSerializer.Serialize(again, Json));
        var after = await Data<SetResponse>(await client.GetAsync(root));
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(2, (await Data<SetVersionResponse[]>(await client.GetAsync($"{root}/versions"))).Length);

        foreach (var (caller, url) in new[]
        {
            (client, $"{root}/health?version=999"), (other, $"{root}/health"),
            (other, $"{root}/health?version=1"), (client, $"/api/v1/sets/{Guid.NewGuid()}/health")
        })
        {
            var response = await caller.GetAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("not_found", (await response.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{root}/health")).StatusCode);
        foreach (var version in new[] { "0", "-1", "invalid" })
        {
            var response = await client.GetAsync($"{root}/health?version={version}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("validation_failed", (await response.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        }
        Assert.Contains("setHealth", (await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"))).EnabledFeatures);
    }

    [Fact]
    public async Task Openapi_health_contract_has_nullable_scores_weights_and_transition_fields()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client("health-schema");
        var schema = JsonNode.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"))!;
        var operation = schema["paths"]!["/api/v1/sets/{id}/health"]!["get"]!;
        Assert.Equal("Sets_Health", operation["operationId"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/SetHealthResponseCommonResult",
            operation["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>());
        var schemas = schema["components"]!["schemas"]!;
        var props = schemas["SetHealthResponse"]!["properties"]!.AsObject();
        Assert.Equal(new[] { "grade", "score", "setId", "subScores", "tracks", "transitions", "version", "warnings", "weights" }, props.Select(p => p.Key).OrderBy(k => k));
        Assert.True(props["score"]!["nullable"]!.GetValue<bool>());
        Assert.True(props["grade"]!["nullable"]!.GetValue<bool>());
        Assert.Equal(new[] { "bpm", "diversity", "energy", "harmonic" },
            schemas["SetHealthWeightsResponse"]!["properties"]!.AsObject().Select(p => p.Key).OrderBy(k => k));
        var transition = schemas["SetHealthTransitionResponse"]!["properties"]!.AsObject();
        Assert.Equal(12, transition.Count);
        foreach (var field in new[] { "fromKey", "toKey", "harmonic", "bpmDelta", "bpm", "energyDelta" })
            Assert.True(transition[field]!["nullable"]!.GetValue<bool>(), field);
        var track = schemas["SetHealthTrackResponse"]!["properties"]!.AsObject();
        Assert.Equal(new[] { "energy", "position", "targetEnergy", "trackId" }, track.Select(p => p.Key).OrderBy(k => k));
        Assert.True(track["energy"]!["nullable"]!.GetValue<bool>());
        Assert.Equal("#/components/schemas/SetHealthTrackResponse", props["tracks"]!["items"]!["$ref"]!.GetValue<string>());
        var alternative = schemas["SetAlternativeResponse"]!["properties"]!.AsObject();
        foreach (var field in new[] { "healthScore", "healthDelta" })
        {
            Assert.Equal("integer", alternative[field]!["type"]!.GetValue<string>());
            Assert.True(alternative[field]!["nullable"]!.GetValue<bool>());
        }
    }
}
