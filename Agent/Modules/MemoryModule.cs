using System.ClientModel;
using System.Net.Http.Headers;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Memory;
using Domain.Tools.Memory;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Memory;
using Infrastructure.Validation;
using Microsoft.Extensions.AI;
using OpenAI;
using StackExchange.Redis;

namespace Agent.Modules;

public static class MemoryModule
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddMemory(IConfiguration config)
        {
            var memoryConfig = config.GetSection("Memory");

            services.AddSingleton<MemoryExtractionQueue>();

            // Recall embeds against the Lemonade server already in the stack, one hop away on
            // the same Docker network, which has no key to send.
            var embeddingOptions = new EmbeddingOptions
            {
                BaseAddress = memoryConfig["Embedding:BaseAddress"] ?? "http://lemonade-embeddings:13305/api/v1/",
                Model = memoryConfig["Embedding:Model"] ?? "Qwen3-Embedding-0.6B-GGUF",
                ApiKey = memoryConfig["Embedding:ApiKey"],
                Dimension = memoryConfig.GetValue("Embedding:Dimension", EmbeddingOptions.DefaultDimension),
                Timeout = TimeSpan.FromSeconds(memoryConfig.GetValue("Embedding:TimeoutSeconds", 5))
            };
            services.AddSingleton(embeddingOptions);

            services.AddSingleton<IMemoryStore, RedisStackMemoryStore>();
            services.AddHostedService(sp => new MemoryIndexVerification(
                sp.GetRequiredService<IConnectionMultiplexer>(),
                RedisStackMemoryStore.IndexName,
                embeddingOptions.Dimension,
                sp.GetRequiredService<ILogger<MemoryIndexVerification>>()));

            services.AddHttpClient<IEmbeddingService, EmbeddingService>(
                    (httpClient, sp) => new EmbeddingService(httpClient, sp.GetRequiredService<EmbeddingOptions>()))
                .ConfigurePrimaryHttpMessageHandler(HostedConnectionPool.CreateHandler)
                // The factory's own two-minute handler rotation would throw the pool away well
                // inside the connection lifetime the handler is configured for, so the handler
                // outlives the factory's default and manages pooling itself.
                .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

            services.AddSingleton<IMemoryExtractor>(sp => new OpenRouterMemoryExtractor(
                SideRequestsTo(config, sp, memoryConfig["Extraction:Model"] ?? "z-ai/glm-4.7-flash"),
                sp.GetRequiredService<IMemoryStore>()));

            services.AddSingleton<IMemoryConsolidator>(sp => new OpenRouterMemoryConsolidator(
                SideRequestsTo(config, sp, memoryConfig["Dreaming:Model"] ?? "z-ai/glm-4.7-flash"),
                sp.GetRequiredService<MemoryJudge>()));

            var recallOptions = new MemoryRecallOptions
            {
                DefaultLimit = memoryConfig.GetValue("Recall:DefaultLimit", 10),
                IncludePersonalityProfile = memoryConfig.GetValue("Recall:IncludePersonalityProfile", true),
                WindowUserTurns = memoryConfig.GetValue("Recall:WindowUserTurns", 3),
                MinSimilarity = memoryConfig.GetValue("Recall:MinSimilarity", 0.40)
            };
            services.AddSingleton(recallOptions);

            var extractionOptions = new MemoryExtractionOptions
            {
                MaxCandidatesPerMessage = memoryConfig.GetValue("Extraction:MaxCandidatesPerMessage", 5),
                WindowMixedTurns = memoryConfig.GetValue("Extraction:WindowMixedTurns", 6)
            };
            services.AddSingleton(extractionOptions);

            var dreamingOptions = new MemoryDreamingOptions
            {
                CronSchedule = memoryConfig["Dreaming:CronSchedule"] ?? "0 3 * * *",
                DecayDays = memoryConfig.GetValue("Dreaming:DecayDays", 30),
                DecayFactor = memoryConfig.GetValue("Dreaming:DecayFactor", 0.9),
                DecayFloor = memoryConfig.GetValue("Dreaming:DecayFloor", 0.1)
            };
            services.AddSingleton(dreamingOptions);

            // The three Jev judgments' bars, beside the rest of memory's tunables. The judge itself
            // is the one every Jev use shares, registered with TypeSafe's settings.
            services.AddSingleton(memoryConfig.GetSection("Judgments").Get<MemoryJudgmentSettings>() ?? new MemoryJudgmentSettings());
            services.AddSingleton<MemoryJudge>();

            services.AddSingleton<IMemoryRecallHook, MemoryRecallHook>();

            services.AddTransient<IDomainToolFeature, MemoryToolFeature>();

            services.AddSingleton<ICronValidator, CronValidator>();
            services.AddHostedService<MemoryExtractionWorker>();
            services.AddHostedService<MemoryDreamingService>();

            return services;
        }
    }

    // What asks a memory model, on the deployment's settings and with its key for a payer that names none.
    private static SideRequests SideRequestsTo(IConfiguration config, IServiceProvider sp, string model)
    {
        var openRouterConfig = config.GetSection("openRouter");
        var providerRouting = openRouterConfig.GetSection("providerRouting").Get<ProviderRouting>();
        var clients = new PaidChatClients(
            openRouterConfig["apiUrl"]!, openRouterConfig["apiKey"]!, model,
            sp.GetRequiredService<IMetricsPublisher>(),
            openRouterConfig.GetValue<int?>("maxContextTokens"),
            providerRouting,
            plans: sp.GetService<ChatGptPlanSessions>(),
            configured: [.. (config.GetSection("patchableModels").Get<PatchableModel[]>() ?? []).Select(m => m.Id)],
            reports: sp.GetService<IHouseholdKeyReports>(),
            answerWithin: openRouterConfig.GetValue<TimeSpan?>("answerTimeout"),
            logger: sp.GetService<ILogger<RefusedKeyReportingChatClient>>());
        return new SideRequests(clients.For, sp.GetRequiredService<ILogger<SideRequests>>());
    }
}