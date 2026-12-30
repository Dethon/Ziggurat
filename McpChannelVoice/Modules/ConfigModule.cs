using Domain.Agents;
using Domain.Contracts;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Speech;
using Infrastructure.Clients.Topics;
using Infrastructure.Clients.Transcription;
using Infrastructure.Judgments;
using Infrastructure.Metrics;
using Mcp.Hosting;
using McpChannelVoice.McpTools;
using McpChannelVoice.Services;
using McpChannelVoice.Services.LocalCommands;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Configuration;
using StackExchange.Redis;

namespace McpChannelVoice.Modules;

public static class ConfigModule
{
    // Voice is the one server whose settings need a second pass after binding: a satellite with no
    // room or locality of its own inherits the hub's. Program.cs stays six lines of ceremony.
    public static VoiceSettings GetVoiceSettings(this IConfigurationBuilder configBuilder) =>
        configBuilder.BindSettings<VoiceSettings>().WithResolvedLocalityDefaults();

    public static IServiceCollection ConfigureVoiceChannel(
        this IServiceCollection services,
        VoiceSettings settings)
    {
        var redisConnection = settings.RedisConnectionString;
        if (settings.Metrics.Url.Length == 0)
        {
            // The metrics feed's alone: topics are minted by the agent.
            services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisConnection));
        }

        services
            .AddSingleton(new SatelliteRegistry(settings.Satellites))
            .AddMetricsPublishing("mcp-channel-voice", settings.Metrics)
            .AddAccountResolver(settings.Accounts, settings.Mcp.SharedSecret)
            .AddSingleton<MutableAgentCatalog>()
            .AddSingleton<IAgentCatalog>(sp => sp.GetRequiredService<MutableAgentCatalog>())
            .AddSingleton<IMutableAgentCatalog>(sp => sp.GetRequiredService<MutableAgentCatalog>())
            .AddSingleton(TimeProvider.System)
            // A conversation's topic is the agent's to mint and keep; this server holds no topic store.
            .AddAgentClient(settings.Agent);

        services
            .AddSingleton<SatelliteSessionRegistry>()
            .AddSingleton(new VoiceCommandMatcher(settings.Commands))
            .AddSingleton<ILocalCommandHandler, SpeakerVolumeCommandHandler>()
            .AddSingleton<LocalCommandDispatcher>()
            .AddSingleton<TranscriptDispatcher>(sp => new TranscriptDispatcher(
                sp.GetRequiredService<ChannelNotificationEmitter>(),
                sp.GetRequiredService<IAccountResolver>(),
                sp.GetRequiredService<IMetricsPublisher>(),
                sp.GetRequiredService<VoiceConversationManager>(),
                sp.GetRequiredService<LocalCommandDispatcher>(),
                sp.GetRequiredService<ReplyTextAccumulator>(),
                avgLogProbThreshold: settings.Stt.OpenAi.AvgLogProbThreshold,
                noSpeechProbThreshold: settings.Stt.OpenAi.NoSpeechProbThreshold,
                shortSpeechAvgLogProbThreshold: settings.Stt.OpenAi.ShortSpeechAvgLogProbThreshold,
                fullThresholdSpeechMs: settings.Stt.OpenAi.FullThresholdSpeechMs,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<TranscriptDispatcher>>()))
            .AddSingleton(sp => new VoiceConversationManager(
                sp.GetRequiredService<ITopicMinter>(),
                sp.GetRequiredService<ReplyTextAccumulator>(),
                sp.GetRequiredService<TimeProvider>(),
                settings.ConversationLifetime,
                sp.GetRequiredService<ILogger<VoiceConversationManager>>()))
            .AddSingleton(sp => new VoiceDeliveryRegistry(
                sp.GetRequiredService<TimeProvider>(),
                settings.ConversationLifetime,
                sp.GetRequiredService<ReplyTextAccumulator>(),
                sp.GetRequiredService<ILogger<VoiceDeliveryRegistry>>()));

        // Streaming TTS reads can outlive the default 100 s client timeout on long replies, so each
        // use bounds itself: speech by the server's silence (OpenAiTextToSpeech.Silence), STT by its
        // RequestTimeout.
        services.AddHttpClient(LemonadeHttp.ClientName)
            .ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan);

        services.AddLemonadeTranscription(settings.Stt.OpenAi.ToTranscriptionClientConfig());

        services.AddSingleton<Services.Tse.ITseExtractorClient>(sp =>
            new Services.Tse.TseExtractorClient(
                // No HttpClient.Timeout: the client arms its own deadline from Tse.TimeoutMs via a
                // linked token, so the framework's 100s default must not silently cap it — an owner
                // raising TimeoutMs above 100s would otherwise get a misreported sidecar failure.
                new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
                settings.Tse,
                sp.GetRequiredService<ILogger<Services.Tse.TseExtractorClient>>()));
        services.AddSingleton(sp => new Services.Tse.TseAuditTrail(
            settings.Tse.AuditDir,
            settings.Tse.AuditMaxPairs,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<Services.Tse.TseAuditTrail>>()));

        services.AddSingleton<ISpeechToText>(sp =>
        {
            var sttLogger = sp.GetRequiredService<ILogger<McpChannelVoice.Services.Stt.OpenAiSpeechToText>>();
            var overBudget = McpChannelVoice.Services.Stt.WhisperPromptBuilder.OverBudgetPromptSources(settings);
            if (overBudget.Count > 0)
            {
                sttLogger.LogWarning(
                    "Whisper prompt template(s) longer than MaxPromptChars={MaxChars} are posted whole, "
                    + "and whisper.cpp truncates keeping the tail — the front of the vocabulary is lost: {Sources}",
                    settings.Stt.OpenAi.MaxPromptChars, string.Join(", ", overBudget));
            }

            var inner = new McpChannelVoice.Services.Stt.OpenAiSpeechToText(
                sp.GetRequiredService<Domain.Contracts.IAudioTranscriber>(),
                settings.Stt.OpenAi);

            var segmented = McpChannelVoice.Services.Stt.SegmentedSpeechToText.Wrap(
                inner, settings.Stt.Streaming, settings.WyomingClient, sp.GetRequiredService<ILoggerFactory>());
            return Services.Tse.TseSpeechToText.Wrap(
                segmented,
                settings.Tse,
                sp.GetRequiredService<Services.Tse.ITseExtractorClient>(),
                sp.GetRequiredService<Services.Tse.TseAuditTrail>(),
                sp.GetRequiredService<Domain.Contracts.IMetricsPublisher>(),
                sp.GetRequiredService<ILoggerFactory>());
        });

        services.AddSingleton<ISpeakerVerifier>(sp =>
            new SpeakerVerifier(
                settings.SpeakerVerification,
                () =>
                {
                    var embedder = new OnnxSpeakerEmbedder(settings.SpeakerVerification.ModelPath);
                    var profiles = new SpeakerProfileStore(
                        settings.SpeakerVerification.VoicesPath,
                        embedder,
                        sp.GetRequiredService<ILogger<SpeakerProfileStore>>()).Load();
                    return (embedder, profiles);
                },
                sp.GetRequiredService<ILogger<SpeakerVerifier>>()));

        services.AddHostedService<WyomingSatelliteHost>();
        services.AddSingleton(settings.WyomingClient);
        // One per process: it owns the per-satellite room-noise memory, which is deliberately keyed
        // by satellite so it outlives any single connection.
        services.AddSingleton<SilenceGateFactory>();
        services.AddSingleton(settings.Arbitration);

        services.AddSingleton<ReplyTextAccumulator>();
        services.AddSingleton<ReplySpeaker>();
        services.AddSingleton<SpokenQuestion>();

        // The approval tool reads a spoken answer through Jev, with the word list behind it. This
        // host already takes Infrastructure for the transcription client, and the judge is the
        // same kind of reason.
        services
            .AddTypeSafeJudge(settings.TypeSafe.KeyedBy(settings.OpenRouter.ApiKey))
            .AddSingleton<IApprovalReader>(sp => new JudgedApprovalReader(
                sp.GetRequiredService<Domain.Judgments.IJudge>(),
                settings.Approval.Judgment,
                sp.GetRequiredService<TimeProvider>()));

        // Built here and not on first use: nothing resolves the voice until something is said, so
        // the first reply would wait for the language models, and a language with no model would
        // be found out by whoever spoke first instead of at start.
        var spokenLanguages = settings.Tts.OpenAi.SwitchesVoices
            ? new McpChannelVoice.Services.Tts.LinguaLanguageDetector(
                [.. settings.Tts.OpenAi.Voices.Keys], settings.Tts.OpenAi.VoiceLanguageConfidence)
            : null;

        services.AddSingleton(sp => new OpenAiTextToSpeech(
            sp.GetRequiredService<IHttpClientFactory>(),
            settings.Tts.OpenAi,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<OpenAiTextToSpeech>>()));
        services.AddSingleton(sp => new McpChannelVoice.Services.Tts.SpeechWarmUp(
            sp.GetRequiredService<OpenAiTextToSpeech>(),
            settings.Tts,
            sp.GetRequiredService<ILogger<McpChannelVoice.Services.Tts.SpeechWarmUp>>()));
        services.AddSingleton(sp => new PromptWarmUp(
            sp.GetRequiredService<IAccountResolver>(),
            sp.GetRequiredService<IAgentPrompts>(),
            settings,
            sp.GetRequiredService<ILogger<PromptWarmUp>>()));
        // Metered outermost, over everything every caller — replies, announcements, the approval
        // question — is spoken through.
        services.AddSingleton<ITextToSpeech>(sp =>
            new McpChannelVoice.Services.Tts.MeteredTextToSpeech(
                LanguageVoiceTextToSpeech.Wrap(
                    SilenceTrimmingTextToSpeech.Wrap(
                        sp.GetRequiredService<OpenAiTextToSpeech>(),
                        settings.Tts.OpenAi.TrailingSilenceTrimThreshold),
                    spokenLanguages,
                    settings.Tts.OpenAi),
                sp.GetRequiredService<Domain.Contracts.IMetricsPublisher>()));

        services.AddSingleton(settings.Announce);
        services.AddSingleton<AnnouncementService>();
        services.AddSingleton<ActiveAlertRegistry>();
        services.AddSingleton<WakeArbiter>();
        services.AddHttpClient();
        services.AddSingleton<InsistentAnnouncementController>();

        services
            .AddMcpHost(settings)
            .WithTools<SendReplyTool>()
            .WithTools<RequestApprovalTool>()
            .WithTools<RegisterAgentsTool>()
            .WithTools<CreateConversationTool>()
            .WithTools<SettleAlertTool>()
            // Broadcast: a subscriber that is idle but not yet pruned still receives, so a brief
            // agent gap does not lose an utterance the user would otherwise have to repeat.
            .AddChannelServer(DeliveryPolicy.Broadcast);

        return services;
    }
}