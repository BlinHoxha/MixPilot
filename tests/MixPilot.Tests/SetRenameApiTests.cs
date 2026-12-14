using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Framework.Contracts.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MixPilot.Api;
using MixPilot.Application.Abstractions.AI;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class SetRenameApiTests
{
    private const string Owner = "set-naming-owner";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private static SetRequirementsRequest Requirements => new() { DurationSeconds = 600, EnergyCurve = EnergyCurveType.Wave };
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
        db.Tracks.AddRange(Enumerable.Range(1, 4).Select(i => new Track
        {
            Id = Guid.NewGuid(), Artist = $"Artist {i}", Title = $"Track {i}", DurationSeconds = 300,
            Bpm = 124, Energy = 5, MusicalKey = "8A", Genre = "House", Subgenre = "Progressive House",
            SourceUrl = $"file://localhost/C:/Synthetic/track{i}.wav", Rights = new() { CanReference = true }
        }));
        await db.SaveChangesAsync();
    }
    private static Task<SetResponse> Generate(HttpClient client, string? name = null, string? variant = null) =>
        Generate(client, new() { Name = name, Requirements = Requirements, Variant = variant });
    private static async Task<SetResponse> Generate(HttpClient client, GenerateSetRequest request) =>
        await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", request, Json));

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Missing_or_blank_names_generate_and_suffix_only_within_owner(string input)
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        using var other = factory.Client("other");
        await Seed(factory);
        await Seed(factory, "other");
        var body = new JsonObject { ["requirements"] = JsonSerializer.SerializeToNode(Requirements, Json) };
        if (input != "missing") body["name"] = input == "null" ? null : JsonValue.Create(input);
        var first = await Data<SetResponse>(await client.PostAsJsonAsync("/api/v1/sets/generate", body));
        Assert.Equal("Progressive House - Wave - 10 min", first.Name);
        Assert.Equal(first.Name, (await Generate(other)).Name);
        Assert.Equal(first.Name + " (2)", (await Generate(client)).Name);
        Assert.Equal("A  personal name", (await Generate(client, "  A  personal name  ")).Name);
        Assert.Equal(first.Name, (await Generate(client, first.Name)).Name); // Explicit duplicates remain allowed.
        var features = await Data<CapabilitiesResponse>(await client.GetAsync("/api/v1/capabilities"));
        Assert.Contains("setNaming", features.EnabledFeatures);
    }

    [Fact]
    public async Task Synchronous_profiles_use_the_profile_name_and_points_use_custom_journey()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await Seed(factory);
        EnergyPointRequest[] points = [new(0, 3), new(1, 8)];
        var profile = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync("/api/v1/energy-profiles",
            new SaveEnergyProfileRequest { Name = "Sunset Terrace", Points = points }, Json));
        var saved = await Generate(client, new GenerateSetRequest
        { Requirements = new() { DurationSeconds = 600, EnergyProfileId = profile.Id } });
        Assert.Equal("Progressive House - Sunset Terrace - 10 min", saved.Name);
        var custom = await Generate(client, new GenerateSetRequest
        { Requirements = new() { DurationSeconds = 600, EnergyTargets = points } });
        Assert.Equal("Progressive House - Custom journey - 10 min", custom.Name);
    }

    [Fact]
    public async Task Blank_generation_replay_returns_the_same_set_and_name()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await Seed(factory);
        async Task<(SetResponse Set, bool Replayed)> Send()
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sets/generate")
            { Content = JsonContent.Create(new GenerateSetRequest { Name = " ", Requirements = Requirements }, options: Json) };
            message.Headers.Add("Idempotency-Key", "automatic_set_name");
            var response = await client.SendAsync(message);
            bool replayed = response.Headers.Contains("Idempotent-Replayed");
            return (await Data<SetResponse>(response), replayed);
        }
        var first = await Send();
        await Generate(client); // Occupies the next suffix before replay.
        var replay = await Send();
        Assert.True(replay.Replayed);
        Assert.Equal(JsonSerializer.Serialize(first.Set, Json), JsonSerializer.Serialize(replay.Set, Json));
        await using var db = factory.OwnerContext(Owner);
        Assert.Equal(2, await db.Sets.CountAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" Manual name ")]
    public async Task Rename_preserves_plan_json_versions_approval_health_and_export_history(string? name)
    {
        var clock = new NamingClock();
        using var factory = new ApiFactory(services =>
        { services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(clock); });
        using var client = factory.Client(Owner);
        await Seed(factory);
        var set = await Generate(client, name);
        string root = $"/api/v1/sets/{set.Id}";
        set = await Data<SetResponse>(await client.PostAsJsonAsync(root + "/versions/1/approve",
            new ApproveSetVersionRequest { ExpectedRevision = set.Revision }, Json));
        // Keep an approved historical version while the latest version is a draft.
        set = await Data<SetResponse>(await client.PutAsJsonAsync(root + "/tracks", new EditSetRequest
        { ExpectedRevision = set.Revision, OrderedTrackIds = set.Tracks.Reverse().Select(t => t.TrackId).ToArray() }, Json));
        string versions = JsonSerializer.Serialize(await Data<SetVersionResponse[]>(await client.GetAsync(root + "/versions")), Json);
        string health = JsonSerializer.Serialize(await Data<SetHealthResponse>(await client.GetAsync(root + "/health")), Json);
        string[] plans;
        await using (var db = factory.OwnerContext(Owner))
            plans = await db.Set<SetVersion>().Where(v => v.SetId == set.Id).OrderBy(v => v.Number).Select(v => v.PlanJson).ToArrayAsync();
        var listedBefore = (await Data<Framework.Contracts.Pagination.PageResponse<SetSummaryResponse>>(
            await client.GetAsync("/api/v1/sets")))
            .Items.Single(s => s.Id == set.Id);
        clock.Advance();
        var renameTime = clock.GetUtcNow();
        var renamed = await Data<SetResponse>(await client.PutAsJsonAsync(root + "/name",
            new RenameSetRequest { Name = "  New / name  ", ExpectedRevision = set.Revision }, Json));
        Assert.Equal("New / name", renamed.Name);
        Assert.Equal(set.Revision + 1, renamed.Revision);
        Assert.Equal(set.UpdatedAt, renamed.UpdatedAt);
        var listedAfter = (await Data<Framework.Contracts.Pagination.PageResponse<SetSummaryResponse>>(
            await client.GetAsync("/api/v1/sets")))
            .Items.Single(s => s.Id == set.Id);
        Assert.True(listedAfter.UpdatedAt > listedBefore.UpdatedAt);
        Assert.Equal(set.Version, renamed.Version);
        Assert.Equal(set.ApprovedVersion, renamed.ApprovedVersion);
        Assert.Equal(set.Status, renamed.Status);
        Assert.Equal(JsonSerializer.Serialize(set with { Name = renamed.Name, Revision = renamed.Revision,
            UpdatedAt = renamed.UpdatedAt }, Json), JsonSerializer.Serialize(renamed, Json));
        Assert.Equal(versions, JsonSerializer.Serialize(await Data<SetVersionResponse[]>(await client.GetAsync(root + "/versions")), Json));
        Assert.Equal(health, JsonSerializer.Serialize(await Data<SetHealthResponse>(await client.GetAsync(root + "/health")), Json));
        await using (var db = factory.OwnerContext(Owner))
        {
            Assert.Equal(plans, await db.Set<SetVersion>().Where(v => v.SetId == set.Id).OrderBy(v => v.Number).Select(v => v.PlanJson).ToArrayAsync());
            var persisted = await db.Sets.SingleAsync(s => s.Id == set.Id);
            Assert.Equal(renamed.Name, persisted.Name);
            Assert.Equal(renamed.Revision, persisted.Revision);
            Assert.InRange((persisted.UpdatedAt - renameTime).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        }
        var export = await Data<SetExportResponse>(await client.GetAsync(root + "/export?format=m3u8"));
        Assert.Equal("New _ name v1.m3u8", export.FileName);
        Assert.Equal(1, export.Version);
        await Error(await client.PutAsJsonAsync(root + "/name", new RenameSetRequest
        { Name = "Repeat", ExpectedRevision = set.Revision }, Json), HttpStatusCode.Conflict, "revision_conflict");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Manual name")]
    public async Task Edit_approve_regenerate_and_journey_saves_keep_manual_and_automatic_names(string? name)
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await Seed(factory);
        foreach (string? variant in new string?[] { null, "best", "opening", "path" })
        {
            var set = await Generate(client, name, variant);
            string original = set.Name;
            string root = $"/api/v1/sets/{set.Id}";
            set = await Data<SetResponse>(await client.PutAsJsonAsync(root + "/tracks", new EditSetRequest
            { ExpectedRevision = set.Revision, OrderedTrackIds = set.Tracks.Select(t => t.TrackId).ToArray(),
                LockedTrackIds = [set.Tracks[0].TrackId] }, Json));
            Assert.Equal(original, set.Name);
            set = await Data<SetResponse>(await client.PostAsJsonAsync(root + "/versions/2/approve",
                new ApproveSetVersionRequest { ExpectedRevision = set.Revision }, Json));
            Assert.Equal(original, set.Name);
            set = await Data<SetResponse>(await client.PostAsJsonAsync(root + "/regenerate", new RegenerateSetRequest
            { ExpectedRevision = set.Revision, Requirements = Requirements }, Json));
            Assert.Equal(original, set.Name);
            Assert.Equal(3, set.Version);
            Assert.Equal(variant is null ? "generated" : "journey",
                (await Data<SetResponse>(await client.GetAsync(root + "/versions/1"))).Origin.Kind);
        }
    }

    [Fact]
    public async Task Rename_validation_owner_isolation_and_nonunique_names()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        using var other = factory.Client("other");
        using var anonymous = factory.Client();
        await Seed(factory);
        var set = await Generate(client);
        string url = $"/api/v1/sets/{set.Id}/name";
        foreach (var value in new string?[] { null, "", " ", new('x', 151), "line\nbreak", "tab\t", "\0bad" })
            await Error(await client.PutAsJsonAsync(url, new { name = value, expectedRevision = set.Revision }),
                HttpStatusCode.BadRequest, "validation_failed");
        await Error(await client.PutAsJsonAsync(url, new { expectedRevision = set.Revision }), HttpStatusCode.BadRequest, "validation_failed");
        foreach (int revision in new[] { 0, -1 })
            await Error(await client.PutAsJsonAsync(url, new { name = "Valid", expectedRevision = revision }),
                HttpStatusCode.BadRequest, "validation_failed");
        var request = new RenameSetRequest { Name = "Valid", ExpectedRevision = set.Revision };
        await Error(await other.PutAsJsonAsync(url, request), HttpStatusCode.NotFound, "not_found");
        await Error(await client.PutAsJsonAsync($"/api/v1/sets/{Guid.NewGuid()}/name", request), HttpStatusCode.NotFound, "not_found");
        await Error(await anonymous.PutAsJsonAsync(url, request), HttpStatusCode.Unauthorized, "authentication_required");
        var duplicate = await Generate(client, "Duplicate");
        var renamed = await Data<SetResponse>(await client.PutAsJsonAsync(url,
            new RenameSetRequest { Name = duplicate.Name, ExpectedRevision = set.Revision }));
        Assert.Equal(duplicate.Name, renamed.Name);
        renamed = await Data<SetResponse>(await client.PutAsJsonAsync(url,
            new RenameSetRequest { Name = "  " + new string('x', 150) + "  ", ExpectedRevision = renamed.Revision }));
        Assert.Equal(new string('x', 150), renamed.Name);
        // Generation still applies today's raw-input length validation to explicit names.
        await Error(await client.PostAsJsonAsync("/api/v1/sets/generate", new GenerateSetRequest
        { Name = new string('x', 151), Requirements = Requirements }, Json), HttpStatusCode.BadRequest, "validation_failed");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("  Explicit job  ")]
    public async Task Jobs_store_blank_as_empty_and_name_after_generation(string input)
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        await Seed(factory);
        var body = new JsonObject { ["requirements"] = JsonSerializer.SerializeToNode(Requirements, Json) };
        if (input != "missing") body["name"] = input == "null" ? null : JsonValue.Create(input);
        var job = await Data<SetGenerationJobResponse>(await client.PostAsJsonAsync("/api/v1/set-generation-jobs", body));
        await using (var db = factory.OwnerContext(Owner))
            Assert.Equal(input.Contains("Explicit") ? "Explicit job" : "", (await db.SetGenerationJobs.SingleAsync()).Name);
        await Process(factory);
        var finished = await Data<SetGenerationJobResponse>(await client.GetAsync($"/api/v1/jobs/{job.Id}"));
        Assert.Equal("succeeded", finished.Status);
        var set = await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{finished.ResultSetId}"));
        Assert.Equal(input.Contains("Explicit") ? "Explicit job" : "Progressive House - Wave - 10 min", set.Name);
    }

    [Fact]
    public async Task Profile_jobs_use_resolved_points_and_prompt_jobs_use_interpreted_metadata()
    {
        using var factory = new ApiFactory(services =>
        { services.RemoveAll<ISetPromptInterpreter>(); services.AddSingleton<ISetPromptInterpreter>(new NamingInterpreter()); });
        using var client = factory.Client(Owner);
        await Seed(factory);
        var profile = await Data<EnergyProfileResponse>(await client.PostAsJsonAsync("/api/v1/energy-profiles",
            new SaveEnergyProfileRequest { Name = "Sunset", Points = [new(0, 3), new(1, 8)] }, Json));
        var job = await Data<SetGenerationJobResponse>(await client.PostAsJsonAsync("/api/v1/set-generation-jobs",
            new CreateSetGenerationJobRequest { Requirements = new() { DurationSeconds = 600, EnergyProfileId = profile.Id } }, Json));
        await Process(factory);
        var finished = await Data<SetGenerationJobResponse>(await client.GetAsync($"/api/v1/jobs/{job.Id}"));
        Assert.Equal("Progressive House - Custom journey - 10 min",
            (await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{finished.ResultSetId}"))).Name);
        job = await Data<SetGenerationJobResponse>(await client.PostAsJsonAsync("/api/v1/set-generation-jobs",
            new CreateSetGenerationJobRequest { Prompt = "This prompt must never become the name", Territory = "HU" }, Json));
        await Process(factory);
        finished = await Data<SetGenerationJobResponse>(await client.GetAsync($"/api/v1/jobs/{job.Id}"));
        Assert.Equal("Progressive House - Wave - 10 min",
            (await Data<SetResponse>(await client.GetAsync($"/api/v1/sets/{finished.ResultSetId}"))).Name);
    }

    [Fact]
    public async Task Openapi_exposes_optional_names_and_revisioned_rename_without_new_idempotency_keys()
    {
        using var factory = new ApiFactory();
        using var client = factory.Client(Owner);
        var document = JsonNode.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"))!;
        var schemas = document["components"]!["schemas"]!;
        foreach (string schemaName in new[] { "GenerateSetRequest", "CreateSetGenerationJobRequest" })
        {
            var schema = schemas[schemaName]!;
            Assert.True(schema["properties"]!["name"]!["nullable"]!.GetValue<bool>());
            Assert.Equal(150, schema["properties"]!["name"]!["maxLength"]!.GetValue<int>());
            Assert.DoesNotContain("name", schema["required"]?.AsArray().Select(n => n!.GetValue<string>()) ?? []);
        }
        var operation = document["paths"]!["/api/v1/sets/{id}/name"]!["put"]!;
        Assert.Equal("Sets_Rename", operation["operationId"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/RenameSetRequest",
            operation["requestBody"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/SetResponseCommonResult",
            operation["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>());
        foreach (string code in new[] { "400", "404", "409" }) Assert.NotNull(operation["responses"]![code]);
        Assert.Contains("name", schemas["RenameSetRequest"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(1, schemas["RenameSetRequest"]!["properties"]!["expectedRevision"]!["minimum"]!.GetValue<int>());
        var idempotent = document["paths"]!.AsObject().SelectMany(p => p.Value!.AsObject())
            .Count(o => o.Value?["parameters"]?.AsArray().Any(p => p?["name"]?.GetValue<string>() == "Idempotency-Key") == true);
        Assert.Equal(8, idempotent);
        Assert.DoesNotContain(operation["parameters"]!.AsArray(), p => p?["name"]?.GetValue<string>() == "Idempotency-Key");
    }

    private static async Task Process(ApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var claim = (await scope.ServiceProvider.GetRequiredService<IJobClaimRepository>()
            .ClaimNext(DateTimeOffset.UtcNow, CancellationToken.None))!;
        scope.ServiceProvider.GetRequiredService<JobOwnerContext>().SetForWorker(claim.OwnerKey);
        await scope.ServiceProvider.GetRequiredService<ISetGenerationJobProcessor>().Process(claim.Id, claim.Attempt, CancellationToken.None);
    }
    private sealed class NamingClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance() => now = now.AddMinutes(1);
    }
    private sealed class NamingInterpreter : ISetPromptInterpreter
    {
        public Task<SetIntentResponse> Interpret(SetIntentRequest request, CancellationToken ct) =>
            Task.FromResult(new SetIntentResponse(Requirements, [], [], "test", "test"));
    }
}
