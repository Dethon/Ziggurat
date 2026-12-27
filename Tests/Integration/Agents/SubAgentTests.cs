using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Domain.Prompts;
using Domain.Tools;
using Domain.Tools.SubAgents;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Metrics;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

// A parent hands a task to a subagent and gets its answer back, both turns answered by the fake model.
public class SubAgentTests(RedisFixture redisFixture)
    : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private FakeOpenRouter _model = null!;

    public async Task InitializeAsync() => _model = await FakeOpenRouter.StartAsync();

    public async Task DisposeAsync() => await _model.DisposeAsync();

    // What the parent would be running: a worker names no model of its own.
    private const string WorkerModel = "~deepseek/deepseek-v4-flash-latest:nitro";

    private OpenRouterConfig CreateOpenRouterConfig() => new() { ApiUrl = _model.ApiUrl, ApiKey = "sk-or-fake" };

    private static MultiAgentFactory CreateFactory(OpenRouterConfig config)
    {
        var customAgentRegistry = new CustomAgentRegistry();
        var definitionProvider = FixedHouseholdAgents.Provider(customAgentRegistry);
        var domainToolRegistry = new DomainToolRegistry([]);
        return new MultiAgentFactory(
            null!,
            definitionProvider,
            config,
            domainToolRegistry,
            null);
    }

    [Fact]
    public async Task SubAgent_CompletesTask_ReturnsResult()
    {
        var subAgentDef = new SubAgentDefinition
        {
            Id = "echo-agent",
            Name = "Echo",
            Description = "Echoes back what you say",
            McpServerEndpoints = [],
            CustomInstructions = "You are a simple echo agent. Repeat back exactly what the user says, nothing more."
        };

        var openRouterConfig = CreateOpenRouterConfig();
        var factory = CreateFactory(openRouterConfig);
        var registryOptions = new SubAgentRegistryOptions { SubAgents = [subAgentDef] };

        var approvalHandler = new AutoApproveHandler();
        var featureConfig = new FeatureConfig(
            SubAgentFactory: (def, run) => factory.CreateSubAgent(
                def, approvalHandler,
                new SpawnContext("conv-1", "test-user", ["domain__subagents__*"], UsesOutposts: false, WorkerModel)));

        var toolFeature = new SubAgentToolFeature(registryOptions);

        using var llmClient = FakeTurn.Client(_model);
        var stateStore = new RedisThreadStateStore(redisFixture.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(5) }, TimeProvider.System);
        using var effectiveClient = new ToolApprovalChatClient(llmClient, approvalHandler, "conv-test", ["domain__subagents__*"]);

        await using var agent = new McpAgent(
            TestAgentSpec.Default with
            {
                DisplayName = "parent-agent-test",
                CustomInstructions =
                    "You have access to a subagent tool. Use the echo-agent subagent to echo back: 'Hello from subagent'"
            },
            effectiveClient,
            stateStore,
            NoOpMetricsPublisher.Instance,
            TimeProvider.System,
            toolFeature.GetTools(featureConfig).ToList(),
            []);

        // The parent calls the subagent, the subagent answers its task, and the parent is handed that.
        _model.Script(
            FakeOpenRouter.CallingToolNamed(SubAgentRunTool.Name,
                """{"subAgentId":"echo-agent","prompt":"Echo: 'Hello from subagent'"}"""),
            _ => FakeOpenRouter.Saying("Hello from subagent"));

        var responses = await FakeTurn.RunAsync(agent, "Use the run_subagent tool with echo-agent to echo: 'Hello from subagent'.");

        responses.ShouldContain(r => r.ToolCalls.Contains("run_subagent"),
            "The parent agent should have invoked the run_subagent tool");
        _model.Requests[1].SystemPrompt.ShouldNotBeNull().ShouldContain("echo agent");
        _model.Requests[^1].ToolOutputs.ShouldHaveSingleItem().ShouldContain("Hello from subagent");
    }

    // Where the parent's history is kept, a worker's run is too: what it does is said in its parent's
    // reply while its call is still out, and the run its answer names is the same worker carrying on.
    [Fact]
    public async Task WhatAWorkerDoes_IsSaidInItsParentsReply_AndItsRunIsKeptAndContinued()
    {
        var subAgentDef = new SubAgentDefinition
        {
            Id = "finder", Name = "Finder", McpServerEndpoints = [], CustomInstructions = "You find things."
        };
        var stateStore = new RedisThreadStateStore(
            redisFixture.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(5) }, TimeProvider.System);
        await using var services = new ServiceCollection().AddSingleton<IThreadStateStore>(stateStore).BuildServiceProvider();
        var factory = new MultiAgentFactory(
            services, FixedHouseholdAgents.Provider(new CustomAgentRegistry()), CreateOpenRouterConfig(),
            new DomainToolRegistry([]), null);
        var approvalHandler = new AutoApproveHandler();
        var parent = new AgentKey($"{Random.Shared.NextInt64(1, long.MaxValue)}:1", "parent");
        var featureConfig = new FeatureConfig(
            SubAgentFactory: (def, run) => factory.CreateSubAgent(
                def, approvalHandler,
                new SpawnContext(parent.ConversationId, "test-user", [], UsesOutposts: false, WorkerModel, Run: run)),
            RunsKeptUnder: parent);

        using var llmClient = FakeTurn.Client(_model);
        using var effectiveClient = new ToolApprovalChatClient(llmClient, approvalHandler, "conv-test", ["domain__subagents__*"]);
        await using var agent = new McpAgent(
            TestAgentSpec.Default with { DisplayName = "parent-agent-test" },
            effectiveClient, stateStore, NoOpMetricsPublisher.Instance, TimeProvider.System,
            new SubAgentToolFeature(new SubAgentRegistryOptions { SubAgents = [subAgentDef] }).GetTools(featureConfig).ToList(),
            []);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        _model.Script(
            FakeOpenRouter.CallingToolNamed(SubAgentRunTool.Name, """{"subAgentId":"finder","prompt":"Find the red file"}"""),
            _ => FakeResponsesWire.Stream(new FakeModelReplies.Reply(
                "looking around", new FakeModelReplies.Text(["It is a.txt"], TimeSpan.Zero))),
            _ => FakeOpenRouter.Saying("a.txt"));
        var updates = await agent.RunStreamingAsync("Find the red file.", cancellationToken: cts.Token).ToListAsync(cts.Token);

        var calling = updates.First(u => u.Contents.OfType<FunctionCallContent>().Any());
        var call = calling.Contents.OfType<FunctionCallContent>().Single();
        var said = updates.Single(u => u.Contents.OfType<WorkerActivityContent>().Any());
        var activity = said.Contents.OfType<WorkerActivityContent>().Single();
        activity.CallId.ShouldBe(call.CallId);
        activity.Steps.ShouldHaveSingleItem().Reasoning.ShouldBe("looking around");
        said.MessageId.ShouldBe(calling.MessageId);
        updates.IndexOf(said).ShouldBeLessThan(updates.FindIndex(u => u.Contents.OfType<FunctionResultContent>().Any()));

        var runId = JsonNode.Parse(_model.Requests[^1].ToolOutputs.ShouldHaveSingleItem())!["runId"]!.GetValue<string>();
        var kept = (await stateStore.GetMessagesAsync(new WorkerRunKey(parent, runId).ToString())).ShouldNotBeNull();
        kept.First(m => m.Role == ChatRole.User).GetWorkerCallId().ShouldBe(call.CallId);
        kept.Last().Text.ShouldBe("It is a.txt");

        _model.Script(
            FakeOpenRouter.CallingToolNamed(SubAgentRunTool.Name,
                $$"""{"subAgentId":"finder","prompt":"And the blue one?","runId":"{{runId}}"}"""),
            _ => FakeOpenRouter.Saying("b.txt"),
            _ => FakeOpenRouter.Saying("b.txt"));
        await agent.RunStreamingAsync("And the blue one?", cancellationToken: cts.Token).ToListAsync(cts.Token);

        // The worker's second request reads its first task and answer: the same run, carried on.
        var carriedOn = _model.Requests[^2].Body.ToJsonString();
        carriedOn.ShouldContain("Find the red file");
        carriedOn.ShouldContain("It is a.txt");
        carriedOn.ShouldContain("And the blue one?");
        (await stateStore.GetMessagesAsync(new WorkerRunKey(parent, runId).ToString())).ShouldNotBeNull()
            .Count(m => m.Role == ChatRole.User).ShouldBe(2);
    }

    // The answer of a run that ran out of time tells the model it can be continued: so what the worker
    // had said by then has to be on its run, and the run has to take more.
    [Fact]
    public async Task ARunThatRanOutOfTime_KeepsWhatItSaid_AndIsContinued()
    {
        var subAgentDef = new SubAgentDefinition
        {
            Id = "finder", Name = "Finder", McpServerEndpoints = [], CustomInstructions = "You find things.",
            MaxExecutionSeconds = 3
        };
        var stateStore = new RedisThreadStateStore(
            redisFixture.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(5) }, TimeProvider.System);
        await using var services = new ServiceCollection().AddSingleton<IThreadStateStore>(stateStore).BuildServiceProvider();
        var factory = new MultiAgentFactory(
            services, FixedHouseholdAgents.Provider(new CustomAgentRegistry()), CreateOpenRouterConfig(),
            new DomainToolRegistry([]), null);
        var approvalHandler = new AutoApproveHandler();
        var parent = new AgentKey($"{Random.Shared.NextInt64(1, long.MaxValue)}:1", "parent");
        var tool = new SubAgentRunTool(
            new SubAgentRegistryOptions { SubAgents = [subAgentDef] },
            new FeatureConfig(
                SubAgentFactory: (def, run) => factory.CreateSubAgent(
                    def, approvalHandler,
                    new SpawnContext(parent.ConversationId, "test-user", [], UsesOutposts: false, WorkerModel, Run: run)),
                RunsKeptUnder: parent));

        // The fake model's story is far longer in the telling than the worker is given.
        const string task = "Tell me a very long and detailed story.";
        var timedOut = await tool.RunAsync("finder", task);

        timedOut["errorCode"].ShouldNotBeNull(timedOut.ToJsonString()).GetValue<string>().ShouldBe(ToolError.Codes.Timeout);
        var runId = timedOut["runId"].ShouldNotBeNull().GetValue<string>();
        var kept = (await stateStore.GetMessagesAsync(new WorkerRunKey(parent, runId).ToString())).ShouldNotBeNull();
        kept[0].Text.ShouldBe(task);
        kept[^1].Role.ShouldBe(ChatRole.Assistant);
        kept[^1].Text.ShouldNotBeNullOrWhiteSpace();

        _model.Script(_ => FakeOpenRouter.Saying("It is a.txt"));
        var carriedOn = await tool.RunAsync("finder", "Carry on", runId: runId);

        carriedOn["status"]!.GetValue<string>().ShouldBe("completed");
        _model.Requests[^1].Body.ToJsonString().ShouldContain(task);
    }

    // A run is its worker's whole conversation and grows as its parent's does. Past the size the
    // deployment summarises its model at, which is the one setting its parent's conversation goes by, the
    // run is asked for its own summary and carried on from that: the task it was handed still word for
    // word, the summary kept beside the run and no part of its parent's conversation.
    [Fact]
    public async Task ARunGrownPastTheSizeItsModelIsSummarisedAt_IsCarriedOnFromItsOwnSummary()
    {
        var subAgentDef = new SubAgentDefinition
        {
            Id = "finder", Name = "Finder", McpServerEndpoints = [], CustomInstructions = "You find things."
        };
        var stateStore = new RedisThreadStateStore(
            redisFixture.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(5) }, TimeProvider.System);
        await using var services = new ServiceCollection()
            .AddSingleton<IThreadStateStore>(stateStore)
            .AddSingleton<IConversationCompactions>(stateStore)
            .BuildServiceProvider();
        var factory = new MultiAgentFactory(
            services, FixedHouseholdAgents.Provider(new CustomAgentRegistry()),
            new OpenRouterConfig { ApiUrl = _model.ApiUrl, ApiKey = "sk-or-fake", CompactAtTokens = 1_000 },
            new DomainToolRegistry([]), null);
        var approvalHandler = new AutoApproveHandler();
        var parent = new AgentKey($"{Random.Shared.NextInt64(1, long.MaxValue)}:1", "parent");
        var tool = new SubAgentRunTool(
            new SubAgentRegistryOptions { SubAgents = [subAgentDef] },
            new FeatureConfig(
                SubAgentFactory: (def, run) => factory.CreateSubAgent(
                    def, approvalHandler,
                    new SpawnContext(parent.ConversationId, "test-user", [], UsesOutposts: false, WorkerModel, Run: run)),
                RunsKeptUnder: parent));
        var searched = string.Concat(Enumerable.Repeat("The shelf was searched end to end. ", 300));
        var summary = string.Concat(Enumerable.Repeat("SUMMARY: the red file is a.txt, on the shelf. ", 10)).Trim();

        _model.Script(_ => FakeOpenRouter.Saying($"It is a.txt. {searched}"));
        var started = await tool.RunAsync("finder", "Find the red file");
        var run = new WorkerRunKey(parent, started["runId"].ShouldNotBeNull(started.ToJsonString()).GetValue<string>());
        var before = _model.Requests.Count;

        _model.Script(_ => FakeOpenRouter.Saying(summary), _ => FakeOpenRouter.Saying("b.txt"));
        var carriedOn = await tool.RunAsync("finder", "And the blue one?", runId: run.RunId);

        carriedOn["result"].ShouldNotBeNull(carriedOn.ToJsonString()).GetValue<string>().ShouldBe("b.txt");
        var requests = _model.Requests.Skip(before).Select(r => Texts(r.Body).ToList()).ToList();
        requests.Count.ShouldBe(2);
        requests[0].ShouldContain(text => text.Contains(CompactionPrompt.Ask));
        requests[1].ShouldContain(text => text.Contains(summary));
        requests[1].ShouldContain(text => text.Contains("Find the red file"));
        requests[1].ShouldContain(text => text.Contains("And the blue one?"));
        requests[1].ShouldNotContain(text => text.Contains("The shelf was searched"));
        (await stateStore.FindAsync(run.ToString(), default)).ShouldNotBeNull().Summary.ShouldBe(summary);
        (await stateStore.FindAsync(parent.ToString(), default)).ShouldBeNull();
    }

    // Every string a request holds, whatever the wire it went out on nests it in.
    private static IEnumerable<string> Texts(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => [text],
        JsonArray items => items.SelectMany(Texts),
        JsonObject fields => fields.SelectMany(field => Texts(field.Value)),
        _ => []
    };

    [Fact]
    public async Task SubAgent_EphemeralState_NoRedisKeys()
    {
        var subAgentDef = new SubAgentDefinition
        {
            Id = "test-ephemeral",
            Name = "TestEphemeral",
            McpServerEndpoints = [],
            CustomInstructions = "Reply with exactly the word 'done'."
        };

        var openRouterConfig = CreateOpenRouterConfig();
        var factory = CreateFactory(openRouterConfig);
        var approvalHandler = new AutoApproveHandler();

        var server = redisFixture.Connection.GetServer(redisFixture.Connection.GetEndPoints()[0]);
        var keysBefore = server.Keys(pattern: "*").ToList();

        await using var agent = factory.CreateSubAgent(
            subAgentDef, approvalHandler,
            new SpawnContext("conv-1", "test-user", [], UsesOutposts: false, WorkerModel));
        var userMessage = new ChatMessage(ChatRole.User, "Say done");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var response = await agent
            .RunStreamingAsync([userMessage], cancellationToken: cts.Token)
            .ToUpdateAiResponsePairs()
            .Where(x => x.Item2 is not null)
            .Select(x => x.Item2!)
            .ToListAsync(cts.Token);
        var result = string.Join("", response.Select(r => r.Content).Where(c => !string.IsNullOrEmpty(c)));

        var keysAfter = server.Keys(pattern: "*").ToList();
        keysAfter.Count.ShouldBe(keysBefore.Count,
            "SubAgent should use NullThreadStateStore and write no Redis keys");
        result.ShouldNotBeNullOrEmpty();
    }
}

file sealed class AutoApproveHandler : IToolApprovalHandler
{
    public Task<ToolApprovalResult> RequestApprovalAsync(ApprovalAsk ask, CancellationToken cancellationToken)
        => Task.FromResult(ToolApprovalResult.Approved);

    public Task NotifyAutoApprovedAsync(
        string conversationId, IReadOnlyList<ToolApprovalRequest> requests, ConversationContext? turn,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
}