using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using MixPilot.Infrastructure;

namespace MixPilot.Tests;

// Exercises the production JwtBearer handler with locally signed tokens: no authority is contacted.
public sealed class JwtBearerTests
{
    private const string Issuer = "https://issuer.test";
    private const string Audience = "mixpilot-api";
    private const string Protected = "/api/v1/sets";

    private static readonly SymmetricSecurityKey Key = new(RandomNumberGenerator.GetBytes(64));

    private static ApiFactory Factory() => new(services =>
    {
        services.PostConfigure<AuthenticationOptions>(options =>
        {
            options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        });
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            var metadata = new OpenIdConnectConfiguration { Issuer = Issuer };
            metadata.SigningKeys.Add(Key);
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
        });
    });

    private static async Task<HttpStatusCode> Send(string? token, bool bootstrap = false)
    {
        using var factory = Factory();
        using var host = factory.WithWebHostBuilder(builder => builder
            .UseSetting("Authentication:UseDevelopmentIdentity", "false")
            .UseSetting("Authentication:Authority", Issuer)
            .UseSetting("Authentication:Audience", Audience));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using (var scope = host.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<MixPilotDbContext>().Database.EnsureCreated();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        if (bootstrap)
        {
            using var created = await client.PostAsync("/api/v1/me", null);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        using var response = await client.GetAsync(Protected);
        return response.StatusCode;
    }

    private static async Task<(HttpStatusCode Status, string Code)> BootstrapOnly(string token)
    {
        using var factory = Factory();
        using var host = factory.WithWebHostBuilder(builder => builder
            .UseSetting("Authentication:UseDevelopmentIdentity", "false")
            .UseSetting("Authentication:Authority", Issuer)
            .UseSetting("Authentication:Audience", Audience));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using (var scope = host.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<MixPilotDbContext>().Database.EnsureCreated();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        using var response = await client.PostAsync("/api/v1/me", null);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, System.Text.Json.Nodes.JsonNode.Parse(body)?["code"]?.GetValue<string>() ?? "");
    }

    private static string Token(string issuer = Issuer, string audience = Audience, SecurityKey? key = null,
        bool sign = true, int expiresInMinutes = 10, string? subject = "jwt-user", string? email = "jwt-user@example.test", string emailVerified = "true")
    {
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object>();
        if (subject is not null) claims["sub"] = subject;
        if (email is not null) claims["email"] = email == "two-emails" ? new[] { "a@example.test", "b@example.test" } : email;
        // "true"/"false" become JSON booleans, "none" omits the claim, "str-true"/"str-True"/"str-TRUE" send the STRING, "ws-true" a padded string, "array-*" a JSON array (several claims), "two-emails" an email array, anything else is sent as a string.
        if (emailVerified != "none") claims["email_verified"] = emailVerified switch
        {
            "true" => true, "false" => false, "str-true" => "true", "str-True" => "True", "str-TRUE" => "TRUE", "ws-true" => " true ",
            "array-true" => new object[] { true, true }, "array-mixed" => new object[] { false, true },
            "array-one-true" => new object[] { true }, "array-one-str" => new object[] { "true" }, "array-one-false" => new object[] { false }, "array-empty" => Array.Empty<object>(), _ => emailVerified
        };
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            IssuedAt = now.AddMinutes(-60),
            NotBefore = now.AddMinutes(-60),
            Expires = now.AddMinutes(expiresInMinutes),
            SigningCredentials = sign ? new SigningCredentials(key ?? Key, SecurityAlgorithms.HmacSha256) : null
        });
    }

    [Fact]
    public async Task Valid_token_is_accepted_once_the_account_exists() => Assert.Equal(HttpStatusCode.OK, await Send(Token(), bootstrap: true));

    [Fact]
    public async Task Valid_token_without_an_account_is_refused() => Assert.Equal(HttpStatusCode.Forbidden, await Send(Token()));

    [Theory]
    [InlineData("false", "jwt-user@example.test")]
    [InlineData("yes", "jwt-user@example.test")]
    [InlineData("1", "jwt-user@example.test")]
    [InlineData("none", "jwt-user@example.test")]
    [InlineData("", "jwt-user@example.test")]
    [InlineData("ws-true", "jwt-user@example.test")]
    [InlineData("array-true", "jwt-user@example.test")]
    [InlineData("array-mixed", "jwt-user@example.test")]
    [InlineData("array-one-false", "jwt-user@example.test")]
    [InlineData("array-empty", "jwt-user@example.test")]
    [InlineData("true", null)]
    [InlineData("true", " ")]
    [InlineData("true", "two-emails")]
    public async Task Account_creation_needs_the_providers_verified_email_evidence(string verified, string? email)
    {
        var (status, code) = await BootstrapOnly(Token(email: email, emailVerified: verified));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("email_not_verified", code);
    }

    // Some providers emit email_verified as a string; the policy accepts a JSON boolean true or exactly the string "true" (any letter case):
    // one email claim and one email_verified claim, no trimming, no arrays (ambiguous evidence is refused).
    [Theory]
    [InlineData("true")]
    [InlineData("str-true")]
    [InlineData("str-True")]
    [InlineData("str-TRUE")]
    // The token handler flattens a one-element array into a single claim, so [true] reads as true (documented in docs/api-contract.md);
    // several elements produce several claims and are refused (array-true, array-mixed above).
    [InlineData("array-one-true")]
    [InlineData("array-one-str")]
    public async Task Verified_email_evidence_creates_the_account(string verified)
    {
        var (status, _) = await BootstrapOnly(Token(emailVerified: verified));
        Assert.Equal(HttpStatusCode.Created, status);
    }

    [Fact]
    public async Task Missing_token_is_rejected() => Assert.Equal(HttpStatusCode.Unauthorized, await Send(null));

    [Fact]
    public async Task Expired_token_is_rejected() =>
        // Beyond the handler's default five-minute clock skew.
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Token(expiresInMinutes: -30)));

    [Fact]
    public async Task Wrong_audience_is_rejected() =>
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Token(audience: "another-api")));

    [Fact]
    public async Task Wrong_issuer_is_rejected() =>
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Token(issuer: "https://attacker.test")));

    [Fact]
    public async Task Wrong_signing_key_is_rejected() => Assert.Equal(HttpStatusCode.Unauthorized,
        await Send(Token(key: new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(64)))));

    [Fact]
    public async Task Unsigned_token_is_rejected() =>
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Token(sign: false)));

    [Fact]
    public async Task Token_without_subject_is_forbidden() =>
        Assert.Equal(HttpStatusCode.Forbidden, await Send(Token(subject: null)));
}
