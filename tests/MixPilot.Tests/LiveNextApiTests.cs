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

public sealed class LiveNextApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<CommonResult<T>>(body, Json)!.Data!;
    }

    private static async Task<Track[]> Seed(ApiFactory factory, string owner, int start = 1, int count = 8)
    {
        await using var db = factory.OwnerContext(owner);
        var tracks = Enumerable.Range(start, count).Select(i => new Track
        {
            Id = new Guid(i, 0, 0, new byte[8]), Artist = $"Artist {i}", Title = $"Track {i}", Version = "Mix",
            DurationSeconds = 300, Bpm = 124, Energy = 5, MusicalKey = "8A", Genre = "House",
            Rights = new() { CanReference = true }
        }).ToArray();
        db.Tracks.AddRange(tracks);
        await db.SaveChangesAsync();
        return tracks;
    }

    [Fact]
    public async Task Suggestions_are_owner_scoped_limited_mapped_deterministic_and_read_only()
    {
        using var factory = new ApiFactory();
        string owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        using var other = factory.Client(Guid.NewGuid().ToString());
        var library = await Seed(factory, owner);
        await Data<TrackResponse>(await other.PostAsJsonAsync("/api/v1/tracks", new CreateTrackRequest
        { Artist = "Other", Title = "Other", DurationSeconds = 300, Bpm = 124, Energy = 5, AuthorizationConfirmed = true }));
        var before = await client.GetStringAsync($"/api/v1/tracks/{library[0].Id}");
        var request = new { currentTrackId = library[0].Id, territory = "HU", playedTrackIds = new[] { library[1].Id }, limit = 2 };
        var result = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next", request));
        var again = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next", request));
        Assert.Equal(JsonSerializer.Serialize(result), JsonSerializer.Serialize(again));
        Assert.Equal(library[0].Id, result.CurrentTrackId);
        Assert.Equal("hold", result.EnergyDirection);
        Assert.False(result.DirectionFallback);
        Assert.Equal(6, result.EligibleCount);
        Assert.Equal(library.Skip(2).Take(2).Select(t => t.Id), result.Items.Select(t => t.TrackId));
        var item = result.Items[0];
        Assert.Equal(library[2].Artist, item.Artist);
        Assert.Equal(library[2].Title, item.Title);
        Assert.Equal("Mix", item.Version);
        Assert.Equal(300, item.DurationSeconds);
        Assert.Equal(124m, item.Bpm);
        Assert.Equal("8A", item.MusicalKey);
        Assert.Equal(5, item.Energy);
        Assert.Equal("House", item.Genre);
        Assert.Equal(1, item.Score);
        Assert.Equal(1, item.Transition);
        Assert.Equal(new[] { "BPM ±0", "Compatible Camelot keys.", "Energy 5 → 5" }, item.Reasons);
        Assert.Equal(item.KeyReason, item.Reasons[1]);
        var defaults = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next",
            new { currentTrackId = library[0].Id, territory = "HU" }));
        Assert.Equal(5, defaults.Items.Count);
        Assert.Equal(7, defaults.EligibleCount);
        Assert.Equal(before, await client.GetStringAsync($"/api/v1/tracks/{library[0].Id}"));
        await using var db = factory.OwnerContext(owner);
        Assert.Empty(await db.Sets.ToArrayAsync());
        Assert.Empty(await db.SetGenerationJobs.ToArrayAsync());
        Assert.Equal(8, await db.Tracks.CountAsync());
        Assert.Contains("liveNextTrack", (await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"))).EnabledFeatures);
    }

    [Fact]
    public async Task Missing_and_unowned_current_tracks_are_not_found_and_anonymous_is_unauthorized()
    {
        using var factory = new ApiFactory();
        string owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        using var other = factory.Client(Guid.NewGuid().ToString());
        using var anonymous = factory.Client();
        var track = (await Seed(factory, owner, count: 1))[0];
        foreach (var (caller, id) in new[] { (client, Guid.NewGuid()), (other, track.Id) })
        {
            var response = await caller.PostAsJsonAsync("/api/v1/live/next", new { currentTrackId = id, territory = "HU" });
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("not_found", (await response.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/live/next",
            new { currentTrackId = track.Id, territory = "HU" })).StatusCode);
        var empty = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next",
            new { currentTrackId = track.Id, territory = "HU" }));
        Assert.Equal(0, empty.EligibleCount);
        Assert.Empty(empty.Items);
    }

    [Fact]
    public async Task Invalid_requests_return_validation_errors()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client("live-validation");
        var valid = new JsonObject { ["currentTrackId"] = Guid.NewGuid().ToString(), ["territory"] = "HU" };
        var invalid = new (string Field, JsonNode? Value)[]
        {
            ("currentTrackId", null), ("currentTrackId", JsonValue.Create(Guid.Empty.ToString())),
            ("territory", null), ("territory", JsonValue.Create("hu")), ("territory", JsonValue.Create("USA")),
            ("energyDirection", JsonValue.Create("UP")), ("energyDirection", JsonValue.Create("invalid")),
            ("energyDirection", null), ("bpmWindow", JsonValue.Create(20.01m)), ("bpmWindow", JsonValue.Create(-0.01m)),
            ("limit", JsonValue.Create(0)), ("limit", JsonValue.Create(11)),
            ("playedTrackIds", JsonSerializer.SerializeToNode(Enumerable.Repeat(Guid.NewGuid(), 501))),
            ("playedTrackIds", null), ("genre", JsonValue.Create(new string('x', 101)))
        };
        foreach (var (field, value) in invalid)
        {
            var request = (JsonObject)valid.DeepClone();
            request[field] = value;
            var response = await client.PostAsJsonAsync("/api/v1/live/next", request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("validation_failed", (await response.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        }
        foreach (var missing in new[] { "currentTrackId", "territory" })
        {
            var request = (JsonObject)valid.DeepClone();
            request.Remove(missing);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/live/next", request)).StatusCode);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task Bpm_window_accepts_inclusive_boundaries(int bpmWindow)
    {
        using var factory = new ApiFactory();
        string owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        var library = await Seed(factory, owner, count: 2);
        var result = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next",
            new { currentTrackId = library[0].Id, territory = "HU", bpmWindow }));
        Assert.Equal(1, result.EligibleCount);
        Assert.Equal(library[1].Id, Assert.Single(result.Items).TrackId);
    }

    [Fact]
    public async Task Request_controls_reach_the_engine_and_unknown_metadata_is_supported()
    {
        using var factory = new ApiFactory();
        string owner = Guid.NewGuid().ToString();
        using var client = factory.Client(owner);
        var library = await Seed(factory, owner, count: 4);
        await using (var db = factory.OwnerContext(owner))
        {
            var tracks = await db.Tracks.OrderBy(t => t.Id).ToArrayAsync();
            tracks[1].Energy = 4;
            tracks[2].Energy = 6;
            tracks[3].Bpm = 140;
            await db.SaveChangesAsync();
        }
        foreach (var (direction, expected) in new[] { ("up", library[2].Id), ("down", library[1].Id) })
        {
            var result = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next",
                new { currentTrackId = library[0].Id, territory = "HU", energyDirection = direction, bpmWindow = 0, limit = 1 }));
            Assert.Equal(direction, result.EnergyDirection);
            Assert.False(result.DirectionFallback);
            Assert.Equal(expected, Assert.Single(result.Items).TrackId);
            Assert.Equal(2, result.EligibleCount);
        }
        var filtered = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next",
            new { currentTrackId = library[0].Id, territory = "HU", genre = "Techno" }));
        Assert.Empty(filtered.Items);
        var fallback = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next",
            new { currentTrackId = library[0].Id, territory = "HU", energyDirection = "up",
                playedTrackIds = new[] { library[2].Id }, bpmWindow = 0 }));
        Assert.True(fallback.DirectionFallback);
        Assert.Equal(1, fallback.EligibleCount);
        Assert.Equal(library[1].Id, Assert.Single(fallback.Items).TrackId);
        var emptyFallback = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next",
            new { currentTrackId = library[0].Id, territory = "HU", energyDirection = "down", genre = "Techno" }));
        Assert.True(emptyFallback.DirectionFallback);
        Assert.Empty(emptyFallback.Items);
        await using (var db = factory.OwnerContext(owner))
        {
            var current = await db.Tracks.SingleAsync(t => t.Id == library[0].Id);
            current.Bpm = null;
            current.Energy = null;
            await db.SaveChangesAsync();
        }
        var unknown = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next",
            new { currentTrackId = library[0].Id, territory = "HU", bpmWindow = 0,
                playedTrackIds = Enumerable.Repeat(Guid.NewGuid(), 500).ToArray(), limit = 10 }));
        Assert.Equal(3, unknown.EligibleCount);
        Assert.False(unknown.DirectionFallback);
        Assert.All(unknown.Items, t => { Assert.Equal("BPM unknown", t.Reasons[0]); Assert.Equal("Energy unknown", t.Reasons[2]); });
        var unknownUp = await Data<LiveNextResponse>(await client.PostAsJsonAsync("/api/v1/live/next",
            new { currentTrackId = library[0].Id, territory = "HU", energyDirection = "up", limit = 10 }));
        Assert.False(unknownUp.DirectionFallback);
        Assert.Equal(JsonSerializer.Serialize(unknown.Items), JsonSerializer.Serialize(unknownUp.Items));
    }
}
