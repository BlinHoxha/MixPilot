using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using MixPilot.Contracts;

namespace MixPilot.Tests;

public sealed class BpmValidationApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    [Theory]
    [InlineData("create", "bpm", true)]
    [InlineData("update", "bpm", true)]
    [InlineData("query", "minBpm", true)]
    [InlineData("query", "maxBpm", true)]
    [InlineData("profile", "minBpm", false)]
    [InlineData("profile", "maxBpm", false)]
    [InlineData("requirements", "minBpm", false)]
    [InlineData("requirements", "maxBpm", false)]
    public async Task Decimal_bpm_bounds_are_validated_without_integer_rounding(string endpoint, string field, bool nullable)
    {
        using var factory = new ApiFactory();
        decimal?[] values = nullable
            ? [19.6m, 19.99m, 300.01m, 300.4m, 20m, 300m, 20.01m, 299.99m, null]
            : [19.6m, 19.99m, 300.01m, 300.4m, 20m, 300m, 20.01m, 299.99m];
        foreach (decimal? value in values)
        {
            using var client = factory.Client(Guid.NewGuid().ToString());
            var request = endpoint switch
            {
                "create" => new JsonObject
                {
                    ["artist"] = "DJ", ["title"] = "BPM validation", ["durationSeconds"] = 300,
                    ["authorizationConfirmed"] = true
                },
                "update" => new JsonObject
                {
                    ["artist"] = "DJ", ["title"] = "BPM validation", ["durationSeconds"] = 300
                },
                "profile" => new JsonObject
                {
                    ["displayName"] = "DJ", ["minBpm"] = 20m, ["maxBpm"] = 300m,
                    ["expectedRevision"] = 0
                },
                "requirements" => new JsonObject
                {
                    ["durationSeconds"] = 3600, ["minBpm"] = 20m, ["maxBpm"] = 300m,
                    ["energyCurve"] = "gradualBuild", ["mode"] = "planning", ["territory"] = "HU",
                    ["excludedTrackIds"] = new JsonArray()
                },
                "query" => new JsonObject(),
                _ => throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint, "Unknown test endpoint.")
            };
            request[field] = value is { } bpm ? JsonValue.Create(bpm) : null;
            HttpResponseMessage response;
            if (endpoint == "query")
            {
                string query = value is { } number ? $"?{field}={number.ToString(CultureInfo.InvariantCulture)}" : $"?{field}=";
                response = await client.GetAsync("/api/v1/tracks" + query);
            }
            else if (endpoint == "profile")
                response = await client.PutAsJsonAsync("/api/v1/me/profile", request, Json);
            else if (endpoint == "requirements")
                response = await client.PostAsJsonAsync("/api/v1/sets/eligibility", request, Json);
            else if (endpoint == "update")
            {
                using var created = await client.PostAsJsonAsync("/api/v1/tracks", new CreateTrackRequest
                { Artist = "DJ", Title = "BPM validation", DurationSeconds = 300, Bpm = 124, AuthorizationConfirmed = true }, Json);
                string createdBody = await created.Content.ReadAsStringAsync();
                Assert.True(created.IsSuccessStatusCode, createdBody);
                var track = JsonSerializer.Deserialize<CommonResult<TrackResponse>>(createdBody, Json)!.Data!;
                request["expectedRevision"] = track.Revision;
                response = await client.PutAsJsonAsync($"/api/v1/tracks/{track.Id}", request, Json);
            }
            else
                response = await client.PostAsJsonAsync("/api/v1/tracks", request, Json);
            using (response)
            {
                string body = await response.Content.ReadAsStringAsync();
                if (value is < 20 or > 300)
                {
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    Assert.Equal("validation_failed", JsonNode.Parse(body)!["code"]!.GetValue<string>());
                }
                else
                    Assert.True(response.IsSuccessStatusCode, $"{endpoint}.{field}={value}: {response.StatusCode}: {body}");
            }
        }
    }
}
