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

    private static async Task<HttpStatusCode> Send(string? token)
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
        using var response = await client.GetAsync(Protected);
        return response.StatusCode;
    }

    private static string Token(string issuer = Issuer, string audience = Audience, SecurityKey? key = null,
        bool sign = true, int expiresInMinutes = 10, string? subject = "jwt-user")
    {
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object>();
        if (subject is not null) claims["sub"] = subject;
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
    public async Task Valid_token_is_accepted() => Assert.Equal(HttpStatusCode.OK, await Send(Token()));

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
