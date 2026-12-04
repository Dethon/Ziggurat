using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Monitor;
using Domain.Prompts;
using Domain.Security;
using Domain.Tools.FileSystem;
using Domain.Tools.Memory;
using Domain.Tools.SubAgents;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain;

namespace Tests.Integration.Agents;

public sealed partial class AppTurnAgentTests
{
    private const string ScheduleWrite =
        """{"filePath":"/schedules/jonas/water/schedule.json","content":"{\"prompt\":\"Tell me to drink water\",\"cron\":\"0 8 * * *\"}"}""";

    private static string AnswerOf(FakeChannelConnection apps, string turnKey) =>
        string.Concat(apps.SentReplies.Where(r => r.TurnKey == turnKey && r.ContentType == ReplyContentType.Text).Select(r => r.Content));

    // The kit is a household server of the household's own, which an app declares by its own name, as it
    // declares a shared server by its `sharedServers` key.
    private const string KitName = "kit";

    // The name the agent's tools carry the kit under, which is its address's, not the name it is declared by.
    private string Kit => McpServerEndpoint.Configured(_kit.Endpoint).Server!.Qualifier;

    private string Sugary => McpServerEndpoint.Configured(_server.Endpoint).Server!.Qualifier;

    private FakeOpenRouter.Request RequestFor(string text) =>
        _model.Requests.Where(r => r.Path.Contains("responses", StringComparison.Ordinal))
            .Single(r => r.Body["input"]!.ToJsonString().Contains(text, StringComparison.Ordinal));

    private IReadOnlyList<MetricEvent> Published
    {
        get
        {
            lock (_published)
            {
                return [.. _published];
            }
        }
    }

    private static ChannelMessage Ask(string text = AskText, IReadOnlyList<string>? servers = null, string turnKey = "ask-turn") => new()
    {
        ConversationId = "ask-1",
        Content = text,
        Sender = "app",
        ChannelId = AppChannels.Apps,
        AgentId = "jonas",
        TurnKey = turnKey,
        Principal = new Principal(AppChannels.Apps, _viewer.UserId, _viewer),
        Assertion = TestAssertions.Of(_viewer, AppChannels.Apps),
        AppTurn = _app with { Servers = servers ?? [] },
        // Asked for, and never made: an app's conversation is no topic.
        ReviewCopy = new ReviewCopy { Title = "Ask" }
    };

    private static ChannelMessage Chat() => new()
    {
        ConversationId = "chat-1",
        Content = ChatText,
        Sender = "Fran",
        ChannelId = ChannelIds.SignalR,
        AgentId = "jonas",
        Principal = new Principal(ChannelIds.SignalR, _viewer.UserId, _viewer),
        Assertion = TestAssertions.Of(_viewer, ChannelIds.SignalR)
    };

    private Task<(FakeChannelConnection Apps, FakeChannelConnection Chat)> RunAsync(params ChannelMessage[] messages) =>
        RunAsync(Jonas(), messages);

    private Task<(FakeChannelConnection Apps, FakeChannelConnection Chat)> RunAsync(
        AgentDefinition jonas, params ChannelMessage[] messages) =>
        RunAsync(jonas, Mock.Of<IThreadStateStore>(), messages);

    private Task<(FakeChannelConnection Apps, FakeChannelConnection Chat)> RunAsync(
        AgentDefinition jonas, IThreadStateStore history, params ChannelMessage[] messages) =>
        RunAsync(jonas, history, new Dictionary<string, byte[]>(), messages);

    // history: where the agent keeps its conversations' turns; the others keep none, so each asserts one
    // request per text. images: what the apps channel hands over for each reference it holds.
    private async Task<(FakeChannelConnection Apps, FakeChannelConnection Chat)> RunAsync(
        AgentDefinition jonas, IThreadStateStore history, IReadOnlyDictionary<string, byte[]> images,
        params ChannelMessage[] messages)
    {
        var apps = new FakeChannelConnection { ChannelId = AppChannels.Apps };
        images.ToList().ForEach(image => apps.Attachments[image.Key] = image.Value);
        var chat = new FakeChannelConnection
        {
            ChannelId = ChannelIds.SignalR, HostsReviewCopies = true, ConversationIdToReturn = "topic-1",
            ApprovalAnswer = _personAnswers
        };
        foreach (var message in messages)
        {
            (message.ChannelId == AppChannels.Apps ? apps : chat).WriteUnsigned(message);
        }

        apps.Complete();
        chat.Complete();

        var households = new AgentHouseholds();
        households.Add(Household, [jonas], _features, ownServers: ["vault", KitName]);
        var definitions = new AgentDefinitionProvider(
            new HouseholdAgentSource(households, new SharedServers { Sugary = _server.Endpoint }), new CustomAgentRegistry());

        var monitor = new ChatMonitor(
            [apps, chat],
            Factory(definitions, history, [apps, chat]),
            new ChatThreadResolver(),
            Metrics(),
            RecallHook(definitions),
            new Logger<ChatMonitor>(new LoggerFactory([_warnings])),
            TestAssertions.Verifier(),
            skillPreloader: Preloader,
            agentDefinitions: definitions,
            standing: new HouseholdAccountStanding(households),
            checks: TestCheckCalls.Verifier());

        await monitor.Monitor(CancellationToken.None);
        return (apps, chat);
    }

    // The household's own Jonas, every kind of tool and section an agent can carry: a server with a mount
    // and skills, a household server it set up and is offline, the file tools, workers and memory, a
    // persona, its owner's instructions and a channel's section.
    private AgentDefinition Jonas() => new()
    {
        Id = "jonas",
        Name = "Jonas",
        Description = "The household's assistant.",
        Model = "deepseek/deepseek-v4.1-flash-1017",
        McpServerEndpoints = [_server.Endpoint, "vault"],
        PromptSections = [VoicePrompt.Name],
        EnabledFeatures = ["filesystem", "subagents", "memory"],
        CustomInstructions = "ALWAYS-SIGN-AS-JONAS",
        WhitelistPatterns = ["domain__filesystem*", "mcp__*__whoami", "mcp__*__browse", "mcp__*__web_login"]
    };

    private MultiAgentFactory Factory(
        IAgentDefinitionProvider definitions, IThreadStateStore history, IReadOnlyList<IChannelConnection> channels)
    {
        var services = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            // The agent's own way to a turn's files: asked of the channel that took them.
            .AddSingleton<IAttachmentSource>(new ChannelAttachmentSource(channels))
            .AddSingleton(history)
            .AddSingleton(Mock.Of<IHouseholdKeyReports>())
            .AddSingleton<IOwnServers>(new InProcessOwnServers(new Dictionary<string, string> { [KitName] = _kit.Endpoint }))
            .AddSingleton(McpTestSecret.Credentials)
            .AddSingleton(McpTestSecret.CallTokens)
            // The real screen over the judge, which never answers here: a command headed for a person's own
            // machine is then asked about.
            .AddSingleton<IExecScreen>(new ExecScreen(_judge, new ExecScreenSettings(), TimeProvider.System))
            .AddSingleton(Preloader)
            .BuildServiceProvider();
        return new MultiAgentFactory(
            services, definitions,
            new OpenRouterConfig { ApiUrl = _model.ApiUrl, ApiKey = "deployment-key", PatchableModelIds = [PatchableModel] },
            new DomainToolRegistry(
            [
                new SubAgentToolFeature(new SubAgentRegistryOptions
                {
                    SubAgents = [new SubAgentDefinition { Id = "worker", Name = "Worker", McpServerEndpoints = [] }]
                }),
                new MemoryToolFeature(Mock.Of<IMemoryStore>(), _embeddings.Object)
            ]),
            Metrics());
    }

    // The real recall hook over a person who has something to remember: it recalls for an ordinary turn,
    // so finding nothing of it in the ask's request is the gate, not an empty store.
    private MemoryRecallHook RecallHook(IAgentDefinitionProvider definitions)
    {
        var store = new Mock<IMemoryStore>();
        store.Setup(s => s.HasAnyMemoriesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        store.Setup(s => s.SearchAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<float[]?>(),
                It.IsAny<IEnumerable<MemoryCategory>?>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<double?>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new MemorySearchResult(new MemoryEntry
                {
                    Id = "mem_1", UserId = _viewer.UserId, Category = MemoryCategory.Preference, Content = Remembered,
                    Importance = 0.9, Confidence = 0.9, CreatedAt = DateTimeOffset.UtcNow, LastAccessedAt = DateTimeOffset.UtcNow
                }, 0.9)
            ]);
        _embeddings.Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new float[8]);
        return new MemoryRecallHook(
            store.Object, _embeddings.Object, Mock.Of<IThreadStateStore>(), _extractions, Metrics(), definitions,
            NullLogger<MemoryRecallHook>.Instance, new MemoryRecallOptions());
    }

    private IMetricsPublisher Metrics()
    {
        var metrics = new Mock<IMetricsPublisher>();
        metrics.Setup(m => m.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e =>
            {
                lock (_published)
                {
                    _published.Add(e);
                }
            });
        return metrics.Object;
    }
}