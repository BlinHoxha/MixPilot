using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIFramework.Core.Abstractions;
using Framework.Contracts.Common;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MixPilot.Contracts;
using static MixPilot.Tests.InsightFixtures;

namespace MixPilot.Tests;

/// <summary>Library insights are deterministic analytics: advertised and working with AI disabled or enabled. Both settings are
/// set explicitly (the default test host runs in Development, where AI is enabled).</summary>
public sealed class LibraryInsightsCapabilityTests
{
    private const string Owner = "capability-owner";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    // Every capability that does not depend on AI at the MP-INSIGHT-002 baseline.
    private static readonly string[] AiIndependent =
    [
        "personalLibrary", "csvImport", "rekordboxImport", "collections", "djProfile", "deterministicSetPlanning", "setEditing",
        "setAlternatives", "setVersions", "setGenerationJobs", "djSoftwareExport", "setDeletion", "setEligibility", "setHealth",
        "setJourneys", "liveNextTrack", "customEnergyCurves", "energyProfiles", "setNaming",
    ];

    private class ThrowingProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("Library insights must not invoke an AI model.");
    }

    private static ApiFactory Base() => new(services =>
    {
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(AsOf));
    });

    /// <summary>A host over the base factory's database with AI explicitly on or off and no usable model. With AI off the
    /// provider setting is deliberately unsupported: nothing may read it.</summary>
    private static WebApplicationFactory<Api.Program> Host(ApiFactory factory, bool aiEnabled) => factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("AI:Enabled", aiEnabled ? "true" : "false");
        if (!aiEnabled) builder.UseSetting("AI:Provider", "NoSuchProvider");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IChatModel>();
            services.AddSingleton(DispatchProxy.Create<IChatModel, ThrowingProxy>());
        });
    });

    private static HttpClient Client(WebApplicationFactory<Api.Program> host, string subject)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Subject", subject);
        return client;
    }

    private static async Task<string> Body(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url} -> {(int)response.StatusCode}: {body}");
        return body;
    }
    private static async Task<T> Get<T>(HttpClient client, string url) =>
        JsonSerializer.Deserialize<CommonResult<T>>(await Body(client, url), Json)!.Data!;

    private static async Task<CapabilitiesResponse> Capabilities(bool aiEnabled)
    {
        using var factory = Base(); using var bootstrap = factory.Client(Owner);
        using var host = Host(factory, aiEnabled); using var client = Client(host, Owner);
        return await Get<CapabilitiesResponse>(client, "/api/v1/capabilities");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Library_insights_is_advertised_exactly_once_with_AI_disabled_or_enabled(bool aiEnabled)
    {
        var capabilities = await Capabilities(aiEnabled);
        Assert.Single(capabilities.EnabledFeatures, feature => feature == "libraryInsights");
        Assert.DoesNotContain("libraryInsights", capabilities.PlannedFeatures);
    }

    [Fact]
    public async Task Only_AI_dependent_capabilities_differ_between_the_two_modes()
    {
        var disabled = await Capabilities(false);
        var enabled = await Capabilities(true);
        foreach (var feature in AiIndependent)
        {
            Assert.Contains(feature, disabled.EnabledFeatures);
            Assert.Contains(feature, enabled.EnabledFeatures);
        }
        Assert.DoesNotContain("setExplanations", disabled.EnabledFeatures);
        Assert.Contains("setExplanations", enabled.EnabledFeatures);
        Assert.Equal(["setExplanations"], enabled.EnabledFeatures.Except(disabled.EnabledFeatures).ToArray());
        Assert.Empty(disabled.EnabledFeatures.Except(enabled.EnabledFeatures));
        Assert.Equal(enabled.PlannedFeatures, disabled.PlannedFeatures);
        Assert.Contains("promptInterpretation", disabled.PlannedFeatures);
    }

    [Fact]
    public async Task Both_endpoints_work_with_AI_disabled_and_return_the_same_bytes_as_with_AI_enabled()
    {
        using var factory = Base(); using var bootstrap = factory.Client(Owner);
        var (tracks, sets) = Synthetic(40, 12, seed: 7);
        await using (var db = factory.OwnerContext(Owner)) await Seed(db, tracks, sets);
        using var disabledHost = Host(factory, false); using var disabled = Client(disabledHost, Owner);
        using var enabledHost = Host(factory, true); using var enabled = Client(enabledHost, Owner);

        // The clock is fixed, so asOf is identical and the two bodies must match completely.
        foreach (var url in new[]
        {
            "/api/v1/insights/library/summary",
            "/api/v1/insights/library/summary?scope=approved&forgottenDays=7",
            "/api/v1/insights/library/summary?from=2026-11-01T00:00:00Z&to=2026-12-01T00:00:00Z",
            "/api/v1/insights/library/tracks?pageSize=100",
            "/api/v1/insights/library/tracks?status=used&sortBy=allTimeSavedSetCount&pageSize=10&pageNumber=2",
        })
            Assert.Equal(await Body(enabled, url), await Body(disabled, url));

        var summary = await Get<LibraryInsightsSummaryResponse>(disabled, "/api/v1/insights/library/summary");
        Assert.Equal("savedSets", summary.Basis);
        Assert.Equal(tracks.Count, summary.Library.TrackCount);
        Assert.Equal(12, summary.Sets.InScopeSetCount);
        Assert.InRange(summary.Library.AllTime.UsedTrackCount, 1, tracks.Count);
        Assert.True(summary.Integrity.Complete);
    }

    [Fact]
    public async Task Owners_stay_isolated_with_AI_disabled()
    {
        using var factory = Base(); using var bootstrap = factory.Client(Owner);
        var (tracks, sets) = Synthetic(10, 3, seed: 11);
        await using (var db = factory.OwnerContext(Owner)) await Seed(db, tracks, sets);
        using var host = Host(factory, false);
        using var mine = Client(host, Owner);
        using var other = Client(host, "someone-else");

        Assert.Equal(tracks.Count, (await Get<LibraryInsightsSummaryResponse>(mine, "/api/v1/insights/library/summary")).Library.TrackCount);
        var theirs = await Get<LibraryInsightsSummaryResponse>(other, "/api/v1/insights/library/summary");
        Assert.Equal(0, theirs.Library.TrackCount);
        Assert.Equal(0, theirs.Sets.ExistingSetCount);
        Assert.Equal(0, theirs.UnresolvedTrackReferenceCount);
        Assert.Empty((await Get<LibraryInsightTracksResponse>(other, "/api/v1/insights/library/tracks")).Tracks.Items!);
    }

    [Fact]
    public void Insight_types_depend_on_no_AI_type()
    {
        var types = new[]
        {
            typeof(Api.Controllers.InsightsController), typeof(Application.Services.LibraryInsightService),
            typeof(Infrastructure.Persistence.Repositories.LibraryInsightsRepository),
        };
        foreach (var type in types)
        {
            var dependencies = type.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType.FullName!).ToArray();
            Assert.NotEmpty(dependencies);
            Assert.DoesNotContain(dependencies, name => name.StartsWith("AIFramework.", StringComparison.Ordinal)
                || name.StartsWith("MixPilot.Application.AI.", StringComparison.Ordinal));
        }
    }
}
