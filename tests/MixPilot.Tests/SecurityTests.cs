using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using MixPilot.Api;
using MixPilot.Domain;
using System.Net;
using System.Text.Json.Nodes;

namespace MixPilot.Tests;

public sealed class SecurityTests
{
    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/json")]
    [InlineData("*/*")]
    public async Task Status_responses_use_problem_json_regardless_of_accept(string accept)
    {
        using var factory = new ApiFactory();
        using var anonymous = factory.Client();
        using var authenticated = factory.Client(Guid.NewGuid().ToString());
        foreach (var (client, path, status, code) in new[]
        {
            (anonymous, "/api/v1/sets", HttpStatusCode.Unauthorized, "authentication_required"),
            (authenticated, "/api/v1/no-such-route", HttpStatusCode.NotFound, "not_found")
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Assert.Equal(code, problem["code"]?.GetValue<string>());
            Assert.Equal((int)status, problem["status"]?.GetValue<int>());
            Assert.False(string.IsNullOrWhiteSpace(problem["traceId"]?.GetValue<string>()));
            Assert.False(string.IsNullOrWhiteSpace(problem["title"]?.GetValue<string>()));
        }
    }
    [Fact]
    public void Owner_key_comes_only_from_the_resolved_account()
    {
        var context = new AccountContext();
        var user = new HttpCurrentUser(context);
        Assert.Equal("account_required", Assert.Throws<RuleViolation>(() => user.OwnerKey).Code);
        var account = new Account { Id = Guid.NewGuid(), OwnerKey = AccountKeys.NewOwnerKey(), Issuer = "issuer-a", Subject = "same-user" };
        context.Set(account);
        Assert.Equal(account.OwnerKey, user.OwnerKey);
        Assert.True(AccountKeys.IsOwnerKey(user.OwnerKey));
        Assert.NotEqual(AccountKeys.LegacyOwnerKey("issuer-a", "same-user"), user.OwnerKey);
    }

    [Fact]
    public void Legacy_owner_keys_are_namespaced_by_issuer_and_stay_uppercase_hex()
    {
        Assert.NotEqual(AccountKeys.LegacyOwnerKey("issuer-a", "same-user"), AccountKeys.LegacyOwnerKey("issuer-b", "same-user"));
        Assert.Equal(AccountKeys.LegacyOwnerKey("issuer-a", "same-user"), AccountKeys.LegacyOwnerKey("issuer-a", "same-user"));
        Assert.True(AccountKeys.IsOwnerKey(AccountKeys.LegacyOwnerKey("issuer-a", "same-user")));
    }

    [Fact]
    public void Development_identity_cannot_be_enabled_in_production()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Authentication:UseDevelopmentIdentity", "true");
            // Placeholder so the failure under test is the identity guard, not the (separate) database configuration check.
            builder.UseSetting("ConnectionStrings:MixPilot", "Host=security-test.invalid;Port=1;Database=security-test-only;Username=security-test");
        });
        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("development identity", exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
