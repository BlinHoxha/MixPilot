using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Framework.Contracts.Common;
using MixPilot.Contracts;

namespace MixPilot.Tests;

public sealed class SetExportApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private HttpClient Client() => factory.Client(Guid.NewGuid().ToString());

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        return (await response.Content.ReadFromJsonAsync<CommonResult<T>>(Json))!.Data!;
    }

    private static async Task<JsonObject> Problem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        var problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(code, problem["code"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(problem["traceId"]!.GetValue<string>()));
        return problem;
    }

    private static async Task<SetResponse> CreateSet(HttpClient client, bool mixed = false, bool allSkipped = false)
    {
        var xml = new XElement("DJ_PLAYLISTS", new XElement("COLLECTION", Enumerable.Range(1, 3).Select(i =>
            new XElement("TRACK", new XAttribute("Name", $"Export track {i}"), new XAttribute("Artist", "DJ & Friends"),
                new XAttribute("TotalTime", "300"), new XAttribute("AverageBpm", "124.50"),
                new XAttribute("Genre", "House"), new XAttribute("Comments", "Energy 5"),
                new XAttribute("Location", allSkipped || (mixed && i > 1) ? "https://example.test/track" :
                    $"file://localhost/C:/Music/Export%20track%20{i}.wav"))))).ToString();
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        var imported = await Data<RekordboxImportResponse>(await client.PostAsync(
            "/api/v1/imports/rekordbox?authorizationConfirmed=true", content));
        Assert.Equal(3, imported.CreatedCount);
        var set = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
        { Name = "Evening / set", Requirements = new() { DurationSeconds = 900, Genre = "House" } }, Json));
        Assert.Equal(3, set.Tracks.Count);
        return set;
    }

    private static async Task<SetResponse> Reverse(HttpClient client, SetResponse set) =>
        await Data<SetResponse>(await client.PutAsJsonAsync($"/api/v1/sets/{set.Id}/tracks", new EditSetRequest
        { ExpectedRevision = set.Revision, OrderedTrackIds = set.Tracks.Select(t => t.TrackId).Reverse().ToArray() }));

    private static string[] M3uPaths(SetExportResponse export) => export.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Where(line => !line.StartsWith('#')).ToArray();

    [Fact]
    public async Task Default_uses_latest_without_approval_and_exports_both_formats_in_snapshot_order()
    {
        using var client = Client();
        var set = await Reverse(client, await CreateSet(client));
        var root = $"/api/v1/sets/{set.Id}";
        var before = await Data<SetResponse>(await client.GetAsync(root));
        var m3u8 = await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format=m3u8"));
        Assert.Equal(set.Id, m3u8.SetId);
        Assert.Equal(2, m3u8.Version);
        Assert.Equal(3, m3u8.IncludedCount);
        Assert.Empty(m3u8.SkippedTracks);
        Assert.Equal(SetExportFormat.M3u8, m3u8.Format);
        Assert.Equal("Evening _ set v2.m3u8", m3u8.FileName);
        Assert.Equal("audio/x-mpegurl", m3u8.MediaType);
        Assert.Equal(set.Tracks.Select(t => $"C:\\Music\\{t.Title}.wav"), M3uPaths(m3u8));
        var xml = await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format=rekordbox"));
        Assert.Equal(2, xml.Version);
        Assert.Equal(3, xml.IncludedCount);
        Assert.Equal(SetExportFormat.Rekordbox, xml.Format);
        Assert.Equal("Evening _ set v2.xml", xml.FileName);
        Assert.Equal("application/xml", xml.MediaType);
        var document = XDocument.Parse(xml.Content);
        Assert.Equal(set.Tracks.Select(t => t.Title), document.Root!.Element("COLLECTION")!
            .Elements("TRACK").Select(t => (string?)t.Attribute("Name")));
        var unchanged = await Data<SetResponse>(await client.GetAsync(root));
        Assert.Equal(before.Revision, unchanged.Revision);
        Assert.Equal(before.Version, unchanged.Version);
        Assert.Equal(before.UpdatedAt, unchanged.UpdatedAt);
        Assert.Equal(before.Tracks.Select(t => t.TrackId), unchanged.Tracks.Select(t => t.TrackId));
        Assert.Null(unchanged.ApprovedVersion);
        Assert.Equal(2, (await Data<SetVersionResponse[]>(await client.GetAsync($"{root}/versions"))).Length);
        var capabilities = await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"));
        Assert.Contains("djSoftwareExport", capabilities.EnabledFeatures);
        Assert.DoesNotContain("djSoftwareExport", capabilities.PlannedFeatures);
    }

    [Theory]
    [InlineData("m3u8")]
    [InlineData("rekordbox")]
    public async Task Approval_controls_default_but_explicit_versions_take_precedence(string format)
    {
        using var client = Client();
        var created = await CreateSet(client);
        var root = $"/api/v1/sets/{created.Id}";
        var approved = await Data<SetResponse>(await client.PostAsJsonAsync($"{root}/versions/1/approve",
            new ApproveSetVersionRequest { ExpectedRevision = created.Revision }));
        var edited = await Reverse(client, approved);
        var defaultExport = await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format={format}"));
        Assert.Equal(1, defaultExport.Version);
        Assert.Equal((await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format={format}&version=1"))).Content,
            defaultExport.Content);
        var latest = await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format={format}&version=2"));
        Assert.Equal(2, latest.Version);
        Assert.NotEqual(defaultExport.Content, latest.Content);
        await Data<SetResponse>(await client.PostAsJsonAsync($"{root}/versions/2/approve",
            new ApproveSetVersionRequest { ExpectedRevision = edited.Revision }));
        Assert.Equal(latest.Content, (await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format={format}"))).Content);
        Assert.Equal(defaultExport.Content, (await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format={format}&version=1"))).Content);
    }

    [Theory]
    [InlineData("m3u8")]
    [InlineData("rekordbox")]
    public async Task Mixed_locations_report_original_positions_and_all_skipped_returns_422(string format)
    {
        using var client = Client();
        var set = await CreateSet(client, mixed: true);
        var export = await Data<SetExportResponse>(await client.GetAsync($"/api/v1/sets/{set.Id}/export?format={format}"));
        Assert.Equal(1, export.IncludedCount);
        Assert.Equal(set.Tracks.Where(t => t.Title != "Export track 1")
            .Select(t => new SetExportSkippedTrack(t.Position, t.TrackId, t.Artist, t.Title)), export.SkippedTracks);
        using var skippedClient = Client();
        var skipped = await CreateSet(skippedClient, allSkipped: true);
        var before = await Data<SetResponse>(await skippedClient.GetAsync($"/api/v1/sets/{skipped.Id}"));
        var response = await skippedClient.GetAsync($"/api/v1/sets/{skipped.Id}/export?format={format}");
        var problem = await Problem(response, HttpStatusCode.UnprocessableEntity, "export_no_file_locations");
        Assert.Equal("None of this set's tracks has a file location. Import your library from Rekordbox to export playlists.",
            problem["detail"]!.GetValue<string>());
        var unchanged = await Data<SetResponse>(await skippedClient.GetAsync($"/api/v1/sets/{skipped.Id}"));
        Assert.Equal(before.Revision, unchanged.Revision);
        Assert.Equal(before.Version, unchanged.Version);
        Assert.Equal(before.UpdatedAt, unchanged.UpdatedAt);
        Assert.Equal(before.Tracks.Select(t => t.TrackId), unchanged.Tracks.Select(t => t.TrackId));
        Assert.Single(await Data<SetVersionResponse[]>(await skippedClient.GetAsync($"/api/v1/sets/{skipped.Id}/versions")));
    }

    [Fact]
    public async Task Export_uses_saved_metadata_after_the_live_track_changes_or_is_deleted()
    {
        using var client = Client();
        var set = await CreateSet(client);
        var root = $"/api/v1/sets/{set.Id}";
        var before = await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format=rekordbox"));
        var id = set.Tracks[0].TrackId;
        await Data<TrackResponse>(await client.PutAsJsonAsync($"/api/v1/tracks/{id}", new UpdateTrackRequest
        { ExpectedRevision = 1, Artist = "Changed artist", Title = "Changed title", DurationSeconds = 600 }));
        Assert.Equal(before.Content, (await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format=rekordbox"))).Content);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/tracks/{id}?expectedRevision=2")).StatusCode);
        Assert.Equal(before.Content, (await Data<SetExportResponse>(await client.GetAsync($"{root}/export?format=rekordbox"))).Content);
    }

    [Fact]
    public async Task Unknown_versions_sets_and_other_owners_return_404_and_anonymous_is_401()
    {
        using var client = Client();
        using var other = Client();
        using var anonymous = factory.Client();
        var set = await CreateSet(client);
        foreach (var format in new[] { "m3u8", "rekordbox" })
        {
            var url = $"/api/v1/sets/{set.Id}/export?format={format}";
            await Problem(await client.GetAsync(url + "&version=99"), HttpStatusCode.NotFound, "not_found");
            await Problem(await client.GetAsync($"/api/v1/sets/{Guid.NewGuid()}/export?format={format}"), HttpStatusCode.NotFound, "not_found");
            await Problem(await other.GetAsync(url), HttpStatusCode.NotFound, "not_found");
            await Problem(await other.GetAsync(url + "&version=1"), HttpStatusCode.NotFound, "not_found");
            await Problem(await anonymous.GetAsync(url), HttpStatusCode.Unauthorized, "authentication_required");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("?format=")]
    [InlineData("?format=traktor")]
    [InlineData("?format=0")]
    [InlineData("?format=99")]
    [InlineData("?format=m3u8&version=0")]
    [InlineData("?format=m3u8&version=-1")]
    [InlineData("?format=m3u8&version=abc")]
    [InlineData("?format=m3u8&version=2147483648")]
    public async Task Invalid_or_missing_queries_return_validation_problem_details(string query)
    {
        using var client = Client();
        await Problem(await client.GetAsync($"/api/v1/sets/{Guid.NewGuid()}/export{query}"),
            HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task OpenApi_describes_required_format_optional_bounded_version_and_json_envelope()
    {
        using var client = Client();
        var document = (await client.GetFromJsonAsync<JsonObject>("/swagger/v1/swagger.json"))!;
        var operation = document["paths"]!["/api/v1/sets/{id}/export"]!["get"]!;
        Assert.Equal("Sets_Export", operation["operationId"]!.GetValue<string>());
        var parameters = operation["parameters"]!.AsArray();
        var format = parameters.Single(p => p!["name"]!.GetValue<string>() == "format")!;
        Assert.True(format["required"]!.GetValue<bool>());
        var version = parameters.Single(p => p!["name"]!.GetValue<string>() == "version")!;
        Assert.False(version["required"]?.GetValue<bool>() ?? false);
        Assert.Equal(1, version["schema"]!["minimum"]!.GetValue<int>());
        var content = operation["responses"]!["200"]!["content"]!.AsObject();
        Assert.Equal(["application/json"], content.Select(p => p.Key).ToArray());
        Assert.Equal("#/components/schemas/SetExportResponseCommonResult", content["application/json"]!["schema"]!["$ref"]!.GetValue<string>());
        Assert.Equal(new[] { "m3u8", "rekordbox" }, document["components"]!["schemas"]!["SetExportFormat"]!["enum"]!
            .AsArray().Select(v => v!.GetValue<string>()));
    }
}
