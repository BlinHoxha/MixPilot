using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using MixPilot.Contracts;

namespace MixPilot.Tests;

public sealed class SetAlternativesApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private HttpClient Client() => factory.Client(Guid.NewGuid().ToString());
    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        return JsonSerializer.Deserialize<CommonResult<T>>(body, Json)!.Data!;
    }

    private static async Task<(SetResponse Set, TrackResponse[] Tracks)> CreateSet(HttpClient client, int count = 16)
    {
        var tracks = new List<TrackResponse>();
        for (int i = 0; i < count; i++)
            tracks.Add(await Data<TrackResponse>(await client.PostAsJsonAsync("/api/v1/tracks", new CreateTrackRequest
            {
                Artist = "Alternatives DJ", Title = $"Candidate {i}", Version = "Original", DurationSeconds = 300,
                Bpm = 124, Energy = 5, MusicalKey = "8A", Genre = "House", AuthorizationConfirmed = true
            })));
        var set = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
        { Name = "Alternatives set", Requirements = new() { DurationSeconds = 900, Genre = "House" } }, Json));
        return (set, tracks.ToArray());
    }

    [Fact]
    public async Task Suggestions_are_ranked_owner_scoped_read_only_and_advertised_in_capabilities()
    {
        using var client = Client();
        var (set, tracks) = await CreateSet(client);
        var root = $"/api/v1/sets/{set.Id}";
        var before = await Data<SetResponse>(await client.GetAsync(root));
        var response = await client.GetAsync($"{root}/positions/2/alternatives");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var alternatives = await Data<SetAlternativesResponse>(response);
        Assert.Equal(set.Id, alternatives.SetId);
        Assert.Equal(set.Version, alternatives.Version);
        Assert.Equal(2, alternatives.Position);
        Assert.Equal(set.Tracks[1].TrackId, alternatives.CurrentTrackId);
        Assert.NotNull(alternatives.Current);
        Assert.Equal(alternatives.CurrentTrackId, alternatives.Current.TrackId);
        Assert.Equal("Alternatives DJ", alternatives.Current.Artist);
        Assert.Equal(set.Tracks[1].Title, alternatives.Current.Title);
        Assert.Equal("Original", alternatives.Current.Version);
        Assert.Equal(300, alternatives.Current.DurationSeconds);
        Assert.Equal(124m, alternatives.Current.Bpm);
        Assert.Equal("8A", alternatives.Current.MusicalKey);
        Assert.Equal(5, alternatives.Current.Energy);
        Assert.Equal("House", alternatives.Current.Genre);
        Assert.Equal(1, alternatives.Current.Score);
        Assert.Equal(1, alternatives.Current.Transition);
        Assert.Equal(1, alternatives.Current.EnergyFit);
        Assert.Equal(1, alternatives.Current.DurationFit);
        Assert.Equal(4, alternatives.Current.Reasons.Count);
        Assert.Equal(10, alternatives.Items.Count);
        var used = set.Tracks.Select(t => t.TrackId).ToHashSet();
        var eligible = tracks.Where(t => !used.Contains(t.Id)).OrderBy(t => t.Id).ToArray();
        Assert.Equal(eligible.Take(10).Select(t => t.Id), alternatives.Items.Select(t => t.TrackId));
        Assert.All(alternatives.Items, item =>
        {
            Assert.DoesNotContain(item.TrackId, used);
            Assert.Equal("Alternatives DJ", item.Artist);
            Assert.StartsWith("Candidate ", item.Title);
            Assert.Equal("Original", item.Version);
            Assert.Equal(300, item.DurationSeconds);
            Assert.Equal(124m, item.Bpm);
            Assert.Equal("8A", item.MusicalKey);
            Assert.Equal(5, item.Energy);
            Assert.Equal("House", item.Genre);
            Assert.Equal(1, item.Score);
            Assert.Equal(1, item.Transition);
            Assert.Equal(1, item.EnergyFit);
            Assert.Equal(1, item.DurationFit);
            Assert.InRange(item.Reasons.Count, 2, 4);
        });
        var limited = await Data<SetAlternativesResponse>(await client.GetAsync($"{root}/positions/2/alternatives?limit=1"));
        Assert.Single(limited.Items);
        Assert.Equal(alternatives.Items[0].TrackId, limited.Items[0].TrackId);
        Assert.Equal(alternatives.Items[0].Reasons, limited.Items[0].Reasons);
        var all = await Data<SetAlternativesResponse>(await client.GetAsync($"{root}/positions/2/alternatives?limit=25"));
        Assert.Equal(13, all.Items.Count);
        var again = await Data<SetAlternativesResponse>(await client.GetAsync($"{root}/positions/2/alternatives"));
        Assert.Equal(alternatives.Items.Select(t => t.TrackId), again.Items.Select(t => t.TrackId));
        var unchanged = await Data<SetResponse>(await client.GetAsync(root));
        Assert.Equal(before.Revision, unchanged.Revision);
        Assert.Equal(before.Version, unchanged.Version);
        Assert.Equal(before.UpdatedAt, unchanged.UpdatedAt);
        Assert.Equal(before.Tracks.Select(t => t.TrackId), unchanged.Tracks.Select(t => t.TrackId));
        Assert.Single(await Data<SetVersionResponse[]>(await client.GetAsync($"{root}/versions")));
        var capabilities = await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"));
        Assert.Contains("setAlternatives", capabilities.EnabledFeatures);
    }

    [Fact]
    public async Task Unknown_unowned_missing_and_locked_positions_follow_the_error_contract()
    {
        using var client = Client();
        using var other = Client();
        using var anonymous = factory.Client();
        var (set, _) = await CreateSet(client, 4);
        var root = $"/api/v1/sets/{set.Id}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{root}/positions/1/alternatives")).StatusCode);
        foreach (var (caller, url) in new[]
        {
            (other, $"{root}/positions/1/alternatives"),
            (client, $"/api/v1/sets/{Guid.NewGuid()}/positions/1/alternatives"),
            (client, $"{root}/positions/4/alternatives")
        })
        {
            var missing = await caller.GetAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("not_found", (await missing.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        }
        var locked = await Data<SetResponse>(await client.PutAsJsonAsync($"{root}/tracks", new EditSetRequest
        {
            ExpectedRevision = set.Revision, OrderedTrackIds = set.Tracks.Select(t => t.TrackId).Reverse().ToArray(),
            LockedTrackIds = [set.Tracks[0].TrackId]
        }));
        var lockedPosition = locked.Tracks.Single(t => t.IsLocked).Position;
        var rejected = await client.GetAsync($"{root}/positions/{lockedPosition}/alternatives");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType!.MediaType);
        Assert.Equal("position_locked", (await rejected.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        var newest = await Data<SetAlternativesResponse>(await client.GetAsync($"{root}/positions/1/alternatives"));
        Assert.Equal(2, newest.Version);
        Assert.Equal(locked.Tracks[0].TrackId, newest.CurrentTrackId);
        Assert.Equal(locked.Revision, (await Data<SetResponse>(await client.GetAsync(root))).Revision);
        Assert.Equal(2, (await Data<SetVersionResponse[]>(await client.GetAsync($"{root}/versions"))).Length);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("26")]
    [InlineData("invalid")]
    public async Task Invalid_limits_return_validation_problem_details(string limit)
    {
        using var client = Client();
        var (set, _) = await CreateSet(client, 3);
        var response = await client.GetAsync($"/api/v1/sets/{set.Id}/positions/1/alternatives?limit={limit}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("validation_failed", (await response.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task No_eligible_candidates_returns_empty_items()
    {
        using var client = Client();
        var (set, _) = await CreateSet(client, 3);
        var response = await client.GetAsync($"/api/v1/sets/{set.Id}/positions/2/alternatives");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await Data<SetAlternativesResponse>(response);
        Assert.Empty(result.Items);
        Assert.NotNull(result.Current);
    }

    [Fact]
    public async Task Candidates_are_read_from_the_current_owner_library_with_current_metadata()
    {
        using var client = Client();
        var (set, tracks) = await CreateSet(client, 4);
        var selected = set.Tracks.Select(t => t.TrackId).ToHashSet();
        var unused = tracks.Single(t => !selected.Contains(t.Id));
        using var other = Client();
        await CreateSet(other, 4); // This owner's eligible tracks must never appear in the first owner's response.
        var url = $"/api/v1/sets/{set.Id}/positions/2/alternatives";
        Assert.Equal(unused.Id, Assert.Single((await Data<SetAlternativesResponse>(await client.GetAsync(url))).Items).TrackId);
        await Data<TrackResponse>(await client.PutAsJsonAsync($"/api/v1/tracks/{unused.Id}", new UpdateTrackRequest
        {
            ExpectedRevision = unused.Revision, Artist = unused.Artist, Title = unused.Title,
            DurationSeconds = unused.DurationSeconds, Bpm = 180, Energy = 5, Genre = "House"
        }));
        Assert.Empty((await Data<SetAlternativesResponse>(await client.GetAsync(url))).Items);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Predicted_health_matches_applying_the_first_suggestion_with_the_same_locks(int position)
    {
        using var client = Client();
        var tracks = new List<TrackResponse>();
        var metadata = new[]
        {
            (Artist: "Alpha", Duration: 300, Bpm: 120, Key: "8A", Energy: 3),
            (Artist: "Alpha", Duration: 300, Bpm: 124, Key: "9A", Energy: 5),
            (Artist: "Beta", Duration: 300, Bpm: 140, Key: "11A", Energy: 7),
            (Artist: "Gamma", Duration: 150, Bpm: 128, Key: "10A", Energy: 6),
            (Artist: "Delta", Duration: 250, Bpm: 126, Key: "9B", Energy: 8)
        };
        for (int i = 0; i < metadata.Length; i++)
        {
            var m = metadata[i];
            tracks.Add(await Data<TrackResponse>(await client.PostAsJsonAsync("/api/v1/tracks", new CreateTrackRequest
            {
                Artist = m.Artist, Title = $"What-if {i}", DurationSeconds = m.Duration, Bpm = m.Bpm,
                MusicalKey = m.Key, Energy = m.Energy, AuthorizationConfirmed = true
            }, Json)));
        }
        var generated = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
        { Name = "What-if round trip", Requirements = new() { DurationSeconds = 900, MinBpm = 20, MaxBpm = 300 } }, Json));
        var root = $"/api/v1/sets/{generated.Id}";
        var ids = tracks.Take(3).Select(t => t.Id).ToArray();
        var locks = ids.Where((_, index) => index != position - 1).ToArray();
        var saved = await Data<SetResponse>(await client.PutAsJsonAsync($"{root}/tracks", new EditSetRequest
        { ExpectedRevision = generated.Revision, OrderedTrackIds = ids, LockedTrackIds = locks }, Json));
        var before = await Data<SetResponse>(await client.GetAsync(root));
        var baseline = await Data<SetHealthResponse>(await client.GetAsync($"{root}/health"));
        var suggestions = await Data<SetAlternativesResponse>(await client.GetAsync($"{root}/positions/{position}/alternatives"));
        Assert.Equal(saved.Version, suggestions.Version);
        Assert.NotNull(suggestions.Current);
        Assert.NotNull(baseline.Score);
        Assert.Equal(baseline.Score, suggestions.Current.HealthScore);
        Assert.Equal(0, suggestions.Current.HealthDelta);
        Assert.All(suggestions.Items, item =>
        {
            Assert.NotNull(item.HealthScore);
            Assert.Equal(item.HealthScore - baseline.Score, item.HealthDelta);
        });
        var unchanged = await Data<SetResponse>(await client.GetAsync(root));
        Assert.Equal(JsonSerializer.Serialize(before, Json), JsonSerializer.Serialize(unchanged, Json));
        var candidate = suggestions.Items.First();
        ids[position - 1] = candidate.TrackId;
        var edited = await Data<SetResponse>(await client.PutAsJsonAsync($"{root}/tracks", new EditSetRequest
        { ExpectedRevision = saved.Revision, OrderedTrackIds = ids, LockedTrackIds = locks }, Json));
        var health = await Data<SetHealthResponse>(await client.GetAsync($"{root}/health"));
        Assert.Equal(candidate.HealthScore, health.Score);
        Assert.Equal(candidate.HealthDelta, health.Score - baseline.Score);
        Assert.Equal(locks.OrderBy(id => id), edited.Tracks.Where(t => t.IsLocked).Select(t => t.TrackId).OrderBy(id => id));
        Assert.Equal(ids, health.Tracks.Select(t => t.TrackId));
        var earlier = await Data<SetHealthResponse>(await client.GetAsync($"{root}/health?version={saved.Version}"));
        Assert.Equal(JsonSerializer.Serialize(baseline, Json), JsonSerializer.Serialize(earlier, Json));

        // Changing a different library track must not refresh that track's snapshot in a prediction.
        var predictionBefore = await Data<SetAlternativesResponse>(await client.GetAsync($"{root}/positions/{position}/alternatives"));
        var neighbour = tracks.First(t => locks.Contains(t.Id));
        await Data<TrackResponse>(await client.PutAsJsonAsync($"/api/v1/tracks/{neighbour.Id}", new UpdateTrackRequest
        {
            ExpectedRevision = neighbour.Revision, Artist = "Changed in library", Title = neighbour.Title,
            DurationSeconds = 600, Bpm = 180, MusicalKey = "2B", Energy = 10
        }, Json));
        var predictionAfter = await Data<SetAlternativesResponse>(await client.GetAsync($"{root}/positions/{position}/alternatives"));
        Assert.Equal(JsonSerializer.Serialize(predictionBefore, Json), JsonSerializer.Serialize(predictionAfter, Json));
    }
}
