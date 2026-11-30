using System.Net;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.Monitor;
using Domain.Security;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Infrastructure.Clients.Channels;
using Infrastructure.Metrics;
using Mcp.Hosting;
using McpServerScheduling.Services;
using McpServerScheduling.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain;

namespace Tests.Integration.Agents;

// A page's schedule through to the turn it leaves, as the deployment runs it: written by a built app's page
// through the agent's app route against the real scheduling server, fired by that server's own dispatcher
// once its time comes, read off the agent's connection to the scheduling channel, and handed to the monitor
// with the household's agent built by the real factory against the fake model. The page's write is no turn's,
// so the fire acts for its viewer on the delegation the agent signed, and answers where every unprompted
// fire naming no delivery does. An ask's model may write no schedule there at all.
public sealed class AppScheduleAgentFireTests(McpSchedulingServerFixture scheduling)
    : IClassFixture<McpSchedulingServerFixture>, IAsyncLifetime
{
    private const string Word = "WATERED";

    private static readonly Account _viewer = new(SugaryServer.Her.TenantId, SugaryServer.Her.UserId);

    // A conversation no fire ever has, for the probe that waits for the agent to be polling.
    private const string ProbeConversation = "probe";

    private FakeOpenRouter _model = null!;

    public async Task InitializeAsync() => _model = await FakeOpenRouter.StartAsync();

    public async Task DisposeAsync() => await _model.DisposeAsync();

    private IScheduleStore Store => scheduling.Services.GetRequiredService<IScheduleStore>();

    [Fact]
    public async Task APagesSchedule_FiredByTheDispatcher_RunsAsItsViewer_AndRepliesOnTheDefaultChannel()
    {
        var id = $"water-{Guid.NewGuid():N}"[..14];
        await using (var agent = await AppCallsOverAsync())
        {
            var chores = new AppCallScope { Id = "abc123", Agent = "jonas", Writes = ["/schedules/jonas/**"] };
            using var written = await agent.CallAsync(AppCalls.Operations.Create, chores, new JsonObject
            {
                ["filePath"] = $"/schedules/jonas/{id}",
                ["content"] = $$"""{"prompt":"Reply with only the word {{Word}}","cron":"0 8 * * 1"}"""
            }, TestAssertions.Of(SugaryServer.Her, AppChannels.Apps));
            written.StatusCode.ShouldBe(HttpStatusCode.OK, await written.Content.ReadAsStringAsync());
        }

        var fire = await FireAsync(id);
        fire.ReplyTo.ShouldBe([new ReplyTarget(ChannelIds.SignalR, null)]);

        var fires = new FakeChannelConnection { ChannelId = "scheduling" };
        var signalr = new FakeChannelConnection { ChannelId = ChannelIds.SignalR, ConversationIdToReturn = "topic-1" };
        fires.WriteUnsigned(fire);
        fires.Complete();
        signalr.Complete();
        var definitions = Definitions(Jonas(), new SharedServers(), new FeaturesSection());
        var monitor = new ChatMonitor(
            [fires, signalr],
            Factory(definitions),
            new ChatThreadResolver(),
            NoOpMetricsPublisher.Instance,
            null,
            NullLogger<ChatMonitor>.Instance,
            TestAssertions.Verifier(),
            delegations: TestDelegations.Verifier(),
            agentDefinitions: definitions);

        await monitor.Monitor(CancellationToken.None);

        var request = _model.Requests.ShouldHaveSingleItem();
        request.SystemPrompt.ShouldNotBeNull().ShouldContain("You are Jonas.");
        request.Body["input"]!.ToJsonString().ShouldContain($"Reply with only the word {Word}");
        signalr.CreatedConversations.ShouldHaveSingleItem().AgentId.ShouldBe("jonas");
        signalr.CreatedFor.ShouldHaveSingleItem().ShouldNotBeNull().Account.ShouldBe(_viewer);
        string.Concat(signalr.SentReplies.Where(r => r.ConversationId == "topic-1").Select(r => r.Content)).ShouldContain(Word);
        fires.SentReplies.ShouldBeEmpty("a page's fire answers where the default says, never on the scheduling channel");
        fires.CreatedConversations.ShouldBeEmpty();
    }

    // The same household's agent, the same server, the same write: made by the model of a built app's ask, it
    // is refused before it is sent, as a call nobody may approve, and nothing is stored to fire.
    [Fact]
    public async Task AnAsksModel_WritesNoScheduleThere_RefusedAsACallNobodyMayApprove()
    {
        var id = $"water-{Guid.NewGuid():N}"[..14];
        _model.Script(
            FakeOpenRouter.CallingToolNamed("text_create", new JsonObject
            {
                ["filePath"] = $"/schedules/jonas/{id}/schedule.json",
                ["content"] = $$"""{"prompt":"Reply with only the word {{Word}}","cron":"0 8 * * 1"}"""
            }.ToJsonString()),
            _ => FakeOpenRouter.Saying("Nothing was done."));
        var apps = new FakeChannelConnection { ChannelId = AppChannels.Apps };
        apps.WriteUnsigned(new ChannelMessage
        {
            ConversationId = "ask-1",
            Content = "Remind me to water the plants every Monday",
            Sender = "app",
            ChannelId = AppChannels.Apps,
            AgentId = "jonas",
            TurnKey = "ask-turn",
            Principal = new Principal(AppChannels.Apps, _viewer.UserId, _viewer),
            Assertion = TestAssertions.Of(_viewer, AppChannels.Apps),
            AppTurn = new AppTurn { AppId = "abc123", Instructions = "You keep the household's chores.", Servers = ["scheduling"] },
            ReviewCopy = new ReviewCopy { Title = "Ask" }
        });
        apps.Complete();
        var households = new AgentHouseholds();
        var features = new FeaturesSection { Apps = true };
        var definitions = Definitions(Jonas() with { McpServerEndpoints = [scheduling.McpEndpoint] },
            new SharedServers { Scheduling = scheduling.McpEndpoint }, features, households);
        var monitor = new ChatMonitor(
            [apps],
            Factory(definitions),
            new ChatThreadResolver(),
            NoOpMetricsPublisher.Instance,
            null,
            NullLogger<ChatMonitor>.Instance,
            TestAssertions.Verifier(),
            delegations: TestDelegations.Verifier(),
            agentDefinitions: definitions,
            standing: new HouseholdAccountStanding(households));

        await monitor.Monitor(CancellationToken.None);

        _model.Requests.Last().ToolOutputs.ShouldBe([ApprovalRejection.UnaskableResultFor("domain__filesystem__text_create")]);
        (await Store.GetAsync(_viewer.TenantId, id, CancellationToken.None)).ShouldBeNull();
        string.Concat(apps.SentReplies.Where(r => r.TurnKey == "ask-turn" && r.ContentType == ReplyContentType.Text).Select(r => r.Content))
            .ShouldBe("Nothing was done.");
    }

    // The scheduling server's own dispatcher at the schedule's next run, on a clock standing there, and the
    // fire the agent's connection to its channel reads for it. Gate-on-live delivers only to an agent that has
    // polled, so the server is asked until the agent is listening, with a cancel nobody has, read off first.
    private async Task<ChannelMessage> FireAsync(string id)
    {
        var schedule = (await Store.GetAsync(_viewer.TenantId, id, CancellationToken.None)).ShouldNotBeNull();
        var due = new DateTimeOffset(DateTime.SpecifyKind(schedule.NextRunAt.ShouldNotBeNull(), DateTimeKind.Utc)) + TimeSpan.FromSeconds(1);
        await using var agent = new McpChannelConnection("scheduling", mcpSecret: McpTestSecret.Value, callTokens: McpTestSecret.CallTokens);
        await agent.ConnectAsync(scheduling.McpEndpoint, CancellationToken.None);
        var emitter = scheduling.Services.GetRequiredService<ChannelNotificationEmitter>();
        await Eventually.Until(
            async ValueTask<bool> () => await emitter.EmitCancelAsync(new ChannelCancelNotification { ConversationId = ProbeConversation }),
            "the agent to be polling");
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var messages = agent.Messages.GetAsyncEnumerator(wait.Token);
        (await messages.MoveNextAsync()).ShouldBeTrue();
        messages.Current.ConversationId.ShouldBe(ProbeConversation);

        var dispatcher = new ScheduleDispatcherService(
            Store, scheduling.Services.GetRequiredService<ICronValidator>(), emitter,
            scheduling.Services.GetRequiredService<IHouseholdConfiguration>(),
            scheduling.Services.GetRequiredService<SchedulingSettings>(),
            NullLogger<ScheduleDispatcherService>.Instance, new FakeTimeProvider(due));
        (await dispatcher.DispatchDueAsync(CancellationToken.None)).ShouldBeTrue("the fire reached nobody listening");

        (await messages.MoveNextAsync()).ShouldBeTrue();
        messages.Current.Origin.ShouldNotBeNull().ScheduleId.ShouldBe(id);
        return messages.Current;
    }

    // The agent's app route, its Jonas dialling the scheduling server, as AppWritesLaterTurnsTests drives it.
    private Task<AppCallsAgent> AppCallsOverAsync()
    {
        var households = new AgentHouseholds();
        households.Add(SugaryServer.Her.TenantId, Jonas() with { McpServerEndpoints = [scheduling.McpEndpoint] });
        return AppCallsAgent.StartAsync(households);
    }

    private static AgentDefinition Jonas() => new()
    {
        Id = "jonas",
        Name = "Jonas",
        Description = "The household's assistant.",
        Model = "deepseek/deepseek-v4.1-flash-1017",
        McpServerEndpoints = [],
        EnabledFeatures = ["filesystem"],
        WhitelistPatterns = ["domain__filesystem*"]
    };

    private static AgentDefinitionProvider Definitions(
        AgentDefinition jonas, SharedServers shared, FeaturesSection features, AgentHouseholds? households = null)
    {
        households ??= new AgentHouseholds();
        households.Add(_viewer.TenantId, [jonas], features);
        return new AgentDefinitionProvider(new HouseholdAgentSource(households, shared), new CustomAgentRegistry());
    }

    private MultiAgentFactory Factory(AgentDefinitionProvider definitions)
    {
        var services = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(Mock.Of<IThreadStateStore>())
            .AddSingleton(Mock.Of<IHouseholdKeyReports>())
            .AddSingleton<IOwnServers>(new InProcessOwnServers(new Dictionary<string, string>()))
            .AddSingleton(McpTestSecret.Credentials)
            .AddSingleton(McpTestSecret.CallTokens)
            .BuildServiceProvider();
        return new MultiAgentFactory(
            services, definitions, new OpenRouterConfig { ApiUrl = _model.ApiUrl, ApiKey = "deployment-key" },
            new DomainToolRegistry([]));
    }
}