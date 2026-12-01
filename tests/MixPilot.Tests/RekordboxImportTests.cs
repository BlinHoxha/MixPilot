using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class RekordboxImportTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string Endpoint = "/api/v1/imports/rekordbox?authorizationConfirmed=true";
    private const string OneTrack = "<DJ_PLAYLISTS><COLLECTION><TRACK Name='Example' Artist='DJ' TotalTime='300' /></COLLECTION></DJ_PLAYLISTS>";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<CommonResult<T>>(Json))!.Data!;
    }

    private static async Task<HttpResponseMessage> Import(HttpClient client, string xml, string? key = null,
        string path = Endpoint, string mediaType = "application/xml", bool chunked = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        { Content = new StringContent(xml, Encoding.UTF8, mediaType) };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        if (chunked) request.Headers.TransferEncodingChunked = true;
        // Let Kestrel reject an oversized Content-Length before the client sends the body.
        if (!chunked) request.Headers.ExpectContinue = true;
        return await client.SendAsync(request);
    }

    private static async Task Problem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(code, body["code"]!.GetValue<string>());
        Assert.Equal((int)status, body["status"]!.GetValue<int>());
        Assert.False(string.IsNullOrWhiteSpace(body["traceId"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Sample_maps_fields_counts_duplicates_and_preserves_owner_boundaries()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MixPilot.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var xml = await File.ReadAllTextAsync(Path.Combine(root.FullName, "samples", "rekordbox-sample.xml"));
        string subject = Guid.NewGuid().ToString();
        using var client = factory.Client(subject);
        var result = await Data<RekordboxImportResponse>(await Import(client, xml));
        Assert.Equal(10, result.CreatedCount); Assert.Equal(1, result.SkippedDuplicateCount);
        Assert.Equal(1, result.SkippedInvalidCount); Assert.Equal(3, result.MissingBpmCount);
        Assert.Equal(1, result.MissingKeyCount); Assert.Equal(4, result.MissingEnergyCount);
        Assert.Equal(10, result.CreatedTrackIds.Distinct().Count());
        var first = await Data<TrackResponse>(await client.GetAsync($"/api/v1/tracks/{result.CreatedTrackIds[0]}"));
        Assert.Equal("Paper Sunrise", first.Title); Assert.Equal("Mira Example", first.Artist);
        Assert.Equal("Original", first.Version); Assert.Equal("Imaginary Hours", first.Album);
        Assert.Equal("Fictional Records", first.Label); Assert.Equal("House", first.Genre);
        Assert.Equal(300, first.DurationSeconds); Assert.Equal(124m, first.Bpm);
        Assert.Equal("8A", first.MusicalKey); Assert.Equal(6, first.Energy);
        Assert.Equal("file://localhost/C:/Music/Paper%20Sunrise.wav", first.SourceUrl);
        Assert.Equal(SourceType.MyLibrary, first.Source); Assert.Equal("registeredMetadata", first.Availability);
        Assert.Null(first.ReleaseDate); Assert.Empty(first.Tags); Assert.Equal("", first.Mood);
        Assert.Equal("", first.Subgenre); Assert.Null(first.HasVocals); Assert.Equal(1, first.Revision);
        Assert.True(first.Rights.CanReference); Assert.False(first.Rights.CanMix);
        Assert.False(first.Rights.CanDownload); Assert.False(first.Rights.CanAnalyze);
        await using (var db = factory.OwnerContext(subject))
        {
            Assert.Equal(10, await db.Tracks.CountAsync());
            Assert.All(await db.Tracks.ToArrayAsync(), track => Assert.NotNull(track.AuthorizationDeclaredAt));
        }
        var repeat = await Data<RekordboxImportResponse>(await Import(client, xml, mediaType: "text/xml"));
        Assert.Equal(0, repeat.CreatedCount); Assert.Equal(11, repeat.SkippedDuplicateCount);
        Assert.Equal(1, repeat.SkippedInvalidCount); Assert.Empty(repeat.CreatedTrackIds);
        Assert.Equal(0, repeat.MissingBpmCount); Assert.Equal(0, repeat.MissingKeyCount); Assert.Equal(0, repeat.MissingEnergyCount);
        var unchanged = await Data<TrackResponse>(await client.GetAsync($"/api/v1/tracks/{first.Id}"));
        Assert.Equal(300, unchanged.DurationSeconds); Assert.Equal(124m, unchanged.Bpm); Assert.Equal(1, unchanged.Revision);
        using var other = factory.Client(Guid.NewGuid().ToString());
        var isolated = await Data<RekordboxImportResponse>(await Import(other, xml));
        Assert.Equal(10, isolated.CreatedCount); Assert.Equal(1, isolated.SkippedDuplicateCount);
        Assert.Empty(isolated.CreatedTrackIds.Intersect(result.CreatedTrackIds));
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/tracks/{first.Id}")).StatusCode);
        var capabilities = await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"));
        Assert.Contains("rekordboxImport", capabilities.EnabledFeatures);
    }

    [Fact]
    public async Task Missing_authorization_is_rejected_before_parsing_writing_or_replaying()
    {
        string subject = Guid.NewGuid().ToString();
        using var client = factory.Client(subject);
        await Problem(await Import(client, "invalid XML", path: "/api/v1/imports/rekordbox"),
            HttpStatusCode.UnprocessableEntity, "authorization_required");
        await Problem(await Import(client, OneTrack, path: "/api/v1/imports/rekordbox?authorizationConfirmed=false"),
            HttpStatusCode.UnprocessableEntity, "authorization_required");
        await using (var db = factory.OwnerContext(subject)) Assert.Empty(await db.Tracks.ToArrayAsync());
        var key = $"xml_{Guid.NewGuid():N}";
        await Data<RekordboxImportResponse>(await Import(client, OneTrack, key));
        await Problem(await Import(client, OneTrack, key, path: "/api/v1/imports/rekordbox"),
            HttpStatusCode.UnprocessableEntity, "authorization_required");
        await using (var db = factory.OwnerContext(subject)) Assert.Single(await db.Tracks.ToArrayAsync());
    }

    [Theory]
    [InlineData("<DJ_PLAYLISTS><COLLECTION><TRACK Name='private-marker' Artist='DJ' TotalTime='300'/></COLLECTION>")]
    [InlineData("<wrong><COLLECTION/></wrong>")]
    [InlineData("<DJ_PLAYLISTS/>")]
    [InlineData("<!DOCTYPE DJ_PLAYLISTS [<!ENTITY x SYSTEM 'file:///does-not-exist'>]><DJ_PLAYLISTS><COLLECTION/></DJ_PLAYLISTS>")]
    [InlineData("<!DOCTYPE DJ_PLAYLISTS [<!ENTITY x 'private-marker'>]><DJ_PLAYLISTS><COLLECTION/></DJ_PLAYLISTS>")]
    public async Task Invalid_documents_are_sanitized_and_atomic(string xml)
    {
        var subject = Guid.NewGuid().ToString();
        using var client = factory.Client(subject);
        var response = await Import(client, xml);
        var body = await response.Content.ReadAsStringAsync();
        await Problem(response, HttpStatusCode.BadRequest, "rekordbox_invalid");
        Assert.DoesNotContain("private-marker", body); Assert.DoesNotContain("file:", body);
        Assert.DoesNotContain("XmlException", body);
        await using var db = factory.OwnerContext(subject);
        Assert.Empty(await db.Tracks.ToArrayAsync());
    }

    [Fact]
    public async Task More_than_5000_track_elements_is_rejected_even_when_invalid_or_duplicate()
    {
        var subject = Guid.NewGuid().ToString();
        using var client = factory.Client(subject);
        var xml = "<DJ_PLAYLISTS><COLLECTION>" + string.Concat(Enumerable.Repeat("<TRACK/>", 5001)) + "</COLLECTION></DJ_PLAYLISTS>";
        await Problem(await Import(client, xml), HttpStatusCode.BadRequest, "rekordbox_invalid");
        await using var db = factory.OwnerContext(subject);
        Assert.Empty(await db.Tracks.ToArrayAsync());
    }

    [Fact]
    public async Task Library_overflow_saves_nothing_and_exactly_5000_is_allowed()
    {
        string subject = Guid.NewGuid().ToString();
        using var client = factory.Client(subject);
        await using (var db = factory.OwnerContext(subject))
        {
            db.Tracks.AddRange(Enumerable.Range(0, 4999).Select(i => new Track
            {
                Id = Guid.NewGuid(), Artist = "Existing", Title = $"Track {i}",
                IdentityKey = Track.NormalizeIdentity("Existing", $"Track {i}", ""), DurationSeconds = 300
            }));
            await db.SaveChangesAsync();
        }
        string xml = "<DJ_PLAYLISTS><COLLECTION><TRACK Name='One' Artist='DJ' TotalTime='300'/><TRACK Name='Two' Artist='DJ' TotalTime='300'/></COLLECTION></DJ_PLAYLISTS>";
        await Problem(await Import(client, xml), HttpStatusCode.UnprocessableEntity, "library_limit");
        await using (var db = factory.OwnerContext(subject)) Assert.Equal(4999, await db.Tracks.CountAsync());
        Assert.Equal(1, (await Data<RekordboxImportResponse>(await Import(client, OneTrack))).CreatedCount);
        var repeat = await Data<RekordboxImportResponse>(await Import(client, OneTrack));
        Assert.Equal(0, repeat.CreatedCount); Assert.Equal(1, repeat.SkippedDuplicateCount);
        await using (var db = factory.OwnerContext(subject)) Assert.Equal(5000, await db.Tracks.CountAsync());
    }

    [Fact]
    public async Task Large_raw_body_replays_exactly_and_the_same_key_is_owner_scoped()
    {
        var subject = Guid.NewGuid().ToString();
        using var client = factory.Client(subject);
        string xml = OneTrack.Replace("<COLLECTION>", "<!--" + new string('x', 1024 * 1024) + "--><COLLECTION>");
        var key = $"large_xml_{Guid.NewGuid():N}";
        var first = await Import(client, xml, key);
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.Equal(1, (await Data<RekordboxImportResponse>(first)).CreatedCount);
        var repeat = await Import(client, xml, key);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal(firstBody, await repeat.Content.ReadAsStringAsync());
        Assert.Equal("true", repeat.Headers.GetValues("Idempotent-Replayed").Single());
        await Problem(await Import(client, xml.Replace("Example", "Changed"), key),
            HttpStatusCode.UnprocessableEntity, "idempotency_key_reused");
        using var other = factory.Client(Guid.NewGuid().ToString());
        Assert.Equal(1, (await Data<RekordboxImportResponse>(await Import(other, xml, key))).CreatedCount);
        await using var db = factory.OwnerContext(subject);
        Assert.Single(await db.Tracks.ToArrayAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Kestrel_enforces_endpoint_and_global_limits_with_problem_JSON(bool keyed, bool chunked)
    {
        // TestServer does not enforce Kestrel request limits. Exercise the production server.
        using var server = new ApiFactory();
        server.UseKestrel(0);
        server.StartServer();
        var subject = Guid.NewGuid().ToString();
        using var client = server.Client(subject);
        // ApiFactory.Client uses localhost:80; Kestrel binds an ephemeral port.
        var addresses = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        client.BaseAddress = new Uri(Assert.Single(Assert.IsAssignableFrom<IServerAddressesFeature>(addresses).Addresses));
        client.DefaultRequestHeaders.Accept.ParseAdd("text/plain");
        string? key = keyed ? $"limit_{Guid.NewGuid():N}" : null;
        string xml = OneTrack.Replace("<COLLECTION>", "<!--" + new string('x', 1024 * 1024) + "--><COLLECTION>");
        Assert.Equal(1, (await Data<RekordboxImportResponse>(await Import(client, xml, key, chunked: chunked))).CreatedCount);
        string oversized = OneTrack.Replace("<COLLECTION>", "<!--" + new string('x', 16 * 1024 * 1024) + "--><COLLECTION>");
        await Problem(await Import(client, oversized, key, chunked: chunked), HttpStatusCode.RequestEntityTooLarge, "request_too_large");
        string json = "{\"artist\":\"DJ\",\"title\":\"" + new string('x', 1024 * 1024) + "\",\"durationSeconds\":300,\"authorizationConfirmed\":true}";
        await Problem(await Import(client, json, key, "/api/v1/tracks", "application/json", chunked),
            HttpStatusCode.RequestEntityTooLarge, "request_too_large");
        await using var db = server.OwnerContext(subject);
        Assert.Single(await db.Tracks.ToArrayAsync());
    }
}
