using AIFramework.Core.Abstractions;
using AIFramework.Application.Services;
using AIFramework.Local;
using AIFramework.Azure;
using AIFramework.Aws;
using AIFramework.Ollama;
using System.Globalization;
using MixPilot.Application.AI;
using MixPilot.Application.Abstractions.AI;
using MixPilot.Infrastructure.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Application.Services;
using MixPilot.Domain;
using MixPilot.Infrastructure.Persistence.Repositories;
using MixPilot.Infrastructure.Persistence;

namespace MixPilot.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddMixPilot(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<ITrackRepository, TrackRepository>();
        services.AddScoped<ICollectionRepository, CollectionRepository>();
        services.AddScoped<IEnergyProfileRepository, EnergyProfileRepository>();
        services.AddScoped<IDjProfileRepository, DjProfileRepository>();
        services.AddScoped<ISetRepository, SetRepository>();
        services.AddScoped<IIdempotencyStore, IdempotencyStore>();
        services.AddScoped<ISetGenerationJobRepository, SetGenerationJobRepository>();
        services.AddScoped<IJobClaimRepository, JobClaimRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IAccountStore, AccountStore>();
        services.AddScoped<IAccountService, AccountService>();
        services.AddScoped<ITrackService, TrackService>();
        services.AddScoped<ILiveService, LiveService>();
        services.AddScoped<ICollectionService, CollectionService>();
        services.AddScoped<IEnergyProfileService, EnergyProfileService>();
        services.AddScoped<IDjProfileService, DjProfileService>();
        services.AddScoped<ISetService, SetService>();
        services.AddScoped<ILibraryInsightsRepository, LibraryInsightsRepository>();
        services.AddScoped<ILibraryInsightService, LibraryInsightService>();
        services.AddScoped<SetGenerationJobService>();
        services.AddScoped<ISetGenerationJobService>(provider => provider.GetRequiredService<SetGenerationJobService>());
        services.AddScoped<ISetGenerationJobProcessor>(provider => provider.GetRequiredService<SetGenerationJobService>());
        services.AddScoped<ISetIntentService>(provider => new SetPromptInterpreter(
            provider.GetRequiredService<ITrackRepository>(), provider.GetService<IStructuredGenerationModel>(),
            provider.GetRequiredService<AiFeatureOptions>()));
        services.AddScoped<ISetPromptInterpreter>(provider => provider.GetRequiredService<ISetIntentService>());
        _ = SetIntentSchema.Value;
        services.AddSingleton<DjEngine>();
        bool aiEnabled = bool.TryParse(configuration["AI:Enabled"], out var enabled) && enabled;
        services.AddSingleton(new AiFeatureOptions(aiEnabled));
        if (aiEnabled)
        {
            switch ((configuration["AI:Provider"] ?? "Local").ToUpperInvariant())
            {
                case "LOCAL": services.AddLocalAi(); break;
                case "AZURE":
                    services.AddAzureAi(configuration);
                    var structured = configuration.GetSection("AI:Azure:Structured");
                    if (structured.Exists())
                        services.AddAzureStructuredGeneration(structured.Get<AzureStructuredOptions>()
                            ?? throw new InvalidOperationException("AI:Azure:Structured configuration is invalid."));
                    break;
                case "AWS": services.AddBedrockChat(new(configuration["AI:Aws:Region"] ?? "", configuration["AI:Aws:ModelId"] ?? "")); break;
                case "OLLAMA":
                    services.AddLocalAi();
                    services.AddOllamaModels(ReadOllamaOptions(configuration.GetSection("AI:Ollama")));
                    break;
                default: throw new InvalidOperationException("Unsupported AI provider.");
            }
        }
        else services.AddSingleton<IChatModel, UnavailableChatModel>();
        services.AddScoped<SetExplanationEvidence>();
        services.AddScoped<IKnowledgeRetriever>(provider => provider.GetRequiredService<SetExplanationEvidence>());
        services.AddSingleton<IDocumentProfileCatalog, SetDocumentProfileCatalog>();
        services.AddScoped<KnowledgeAnswerService>();
        services.AddScoped<ISetExplanationService, SetExplanationService>();
        string connectionString = RequireDatabaseConnection(configuration);
        services.AddDbContext<MixPilotDbContext>(options => options.UseNpgsql(connectionString));
        return services;
    }

    // Fail fast at composition time, before the host starts. This checks the configuration only: it parses the value
    // and never opens a connection, so it does not prove the database is reachable (the readiness check does that).
    // There is deliberately no default, and the value is never echoed, because it can contain a password.
    private static string RequireDatabaseConnection(IConfiguration configuration)
    {
        const string invalid = "Database configuration is invalid: ConnectionStrings:MixPilot (environment variable " +
            "ConnectionStrings__MixPilot, or `dotnet user-secrets` in Development) must be an explicit PostgreSQL " +
            "connection string with a Host and a Database. There is no default. The value is not shown.";
        string? value = configuration.GetConnectionString("MixPilot");
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException(invalid);
        try
        {
            var builder = new Npgsql.NpgsqlConnectionStringBuilder(value);
            if (string.IsNullOrWhiteSpace(builder.Host) || string.IsNullOrWhiteSpace(builder.Database))
                throw new InvalidOperationException(invalid);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or KeyNotFoundException or NotSupportedException)
        {
            // Not chained: the parser's message can quote part of the value.
            throw new InvalidOperationException(invalid);
        }
        return value;
    }

    private static OllamaOptions ReadOllamaOptions(IConfigurationSection section)
    {
        const string invalid = "AI:Ollama configuration is invalid.";
        if (!section.Exists() || !Uri.TryCreate(section["Endpoint"], UriKind.Absolute, out var endpoint) ||
            string.IsNullOrWhiteSpace(section["Model"]))
            throw new InvalidOperationException(invalid);
        int contextTokens = ReadInt("ContextTokens", 8192);
        int timeoutSeconds = ReadInt("TimeoutSeconds", 120);
        return new OllamaOptions(endpoint, section["Model"]!, contextTokens, timeoutSeconds);

        int ReadInt(string name, int fallback)
        {
            string? value = section[name];
            if (value is null) return fallback;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                throw new InvalidOperationException(invalid);
            return parsed;
        }
    }
}

