using System.Net;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Extensions;
using Domain.Monitor;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.Domain;
using WebChat.Client.Services.Streaming;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// One chat client per agent, two hosts behind it. Which host a turn goes to is decided by the
// shape of the model the turn resolved to, and nothing else about the turn — tools, history,
// effort — changes with the decision. Asserted on the bytes that reach each stubbed host.
public sealed class HostRoutingChatClientTests
{
    private const string LemonadeAddress = "http://box.test:13305/api/v1";
    private const string LemonadeModel = "lemonade/Qwen3.8-27B-GGUF-UD-Q4_K_XL";

    [Fact]
    public async Task ALemonadeOverride_ReachesTheHostWithTheBareIdTheToolsAndTheEffort()
    {
        var openRouter = new CapturingSseHandler();
        var lemonade = new CapturingSseHandler();
        await using var agent = Agent(Routing(openRouter, lemonade, apiKey: "box-key"));

        await agent.RunStreamingAsync([Patched(LemonadeModel)]).ToListAsync();

        lemonade.CapturedUri!.ToString().ShouldBe($"{LemonadeAddress}/responses");
        lemonade.CapturedAuthorization.ShouldBe("Bearer box-key");
        var body = JsonNode.Parse(lemonade.CapturedBody!)!.AsObject();
        body["model"]!.GetValue<string>().ShouldBe("Qwen3.8-27B-GGUF-UD-Q4_K_XL");
        body["reasoning"]!["effort"]!.GetValue<string>().ShouldBe("high");
        body["tools"]!.AsArray().ShouldContain(t => t!["name"]!.GetValue<string>() == "ping");
        openRouter.CapturedBody.ShouldBeNull();
    }

    // The box's client neither reads a conversation through a summary nor keeps one, so a summary asked
    // on its model is told so and no host is sent "/compact" as words to answer.
    [Fact]
    public async Task ASummaryAsk_OnALemonadeModel_IsToldItCannot_AndReachesNoHost()
    {
        var openRouter = new CapturingSseHandler();
        var lemonade = new CapturingSseHandler();
        await using var agent = Agent(Routing(openRouter, lemonade));
        var ask = Patched(LemonadeModel);
        ask.MarkCompaction();

        var updates = await agent.RunStreamingAsync([ask]).ToListAsync();

        string.Concat(updates.Select(u => u.Text)).ShouldBe(CompactionAnswers.NotOnThisModel);
        lemonade.CapturedBody.ShouldBeNull();
        openRouter.CapturedBody.ShouldBeNull();
    }

    // Through the agent's whole pipeline the ask is still the turn's own message when the hosted client
    // reads it: the host answers, and the model is not sent "/compact" to answer. This agent keeps no
    // summaries, which is what it says.
    [Fact]
    public async Task ASummaryAsk_OnAHostedModel_IsAnsweredByTheHost_AndReachesNoHost()
    {
        var openRouter = new CapturingSseHandler();
        await using var agent = Agent(Routing(openRouter, new CapturingSseHandler()));
        var ask = new ChatMessage(ChatRole.User, "/compact");
        ask.MarkCompaction();
        ask.SetEntryId("ask-1");

        var updates = await agent.RunStreamingAsync([ask]).ToListAsync();

        string.Concat(updates.Select(u => u.Text)).ShouldBe(CompactionAnswers.NowhereToKeepIt);
        openRouter.CapturedBody.ShouldBeNull();
    }

    // "none" is an effort the box honours by not thinking at all, so it has to reach it as itself
    // rather than as an absent field.
    [Fact]
    public async Task AnEffortOfNone_ReachesTheHostAsNone()
    {
        var lemonade = new CapturingSseHandler();
        await using var agent = Agent(Routing(new CapturingSseHandler(), lemonade));

        var message = Patched(LemonadeModel);
        message.SetConfigPatch(new AgentConfigPatch { Model = LemonadeModel, ReasoningEffort = "none" });
        await agent.RunStreamingAsync([message]).ToListAsync();

        JsonNode.Parse(lemonade.CapturedBody!)!["reasoning"]!["effort"]!.GetValue<string>().ShouldBe("none");
    }

    // The two OpenRouter levels with no Microsoft.Extensions.AI member reach the box as their nearest
    // member, as they did before OpenRouter got them by name: the box was verified on those five alone.
    [Theory]
    [InlineData("minimal", "low")]
    [InlineData("max", "xhigh")]
    [InlineData("persistent", "xhigh")]
    public async Task AnEffortOnlyOpenRouterNames_ReachesTheHostAsItsNearestLevel(string effort, string sent)
    {
        var lemonade = new CapturingSseHandler();
        await using var agent = Agent(Routing(new CapturingSseHandler(), lemonade));

        var message = Patched(LemonadeModel);
        message.SetConfigPatch(new AgentConfigPatch { Model = LemonadeModel, ReasoningEffort = effort });
        await agent.RunStreamingAsync([message]).ToListAsync();

        JsonNode.Parse(lemonade.CapturedBody!)!["reasoning"]!["effort"]!.GetValue<string>().ShouldBe(sent);
    }

    [Fact]
    public async Task ALemonadeTurn_StampsItsLatencyUnderTheNamespacedId()
    {
        var metrics = new RecordingMetricsPublisher();
        await using var agent = Agent(Routing(new CapturingSseHandler(), new CapturingSseHandler()), metrics);

        await agent.RunStreamingAsync([Patched(LemonadeModel)]).ToListAsync();

        metrics.Published.OfType<LatencyEvent>().Where(e => e.Stage is LatencyStage.LlmTotal or LatencyStage.LlmFirstToken)
            .ShouldAllBe(e => e.Model == LemonadeModel);
    }

    // The routing client is transparent for an OpenRouter turn: the bytes it sends are the bytes
    // a bare OpenRouter client sends for the same turn at the same moment.
    [Fact]
    public async Task AnOpenRouterTurn_SendsByteForByteWhatTheBareClientSends()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 2, 10, 0, 0, TimeSpan.Zero));
        var routed = new CapturingSseHandler();
        var bare = new CapturingSseHandler();
        using var routing = new HostRoutingChatClient(
            OpenRouter(routed, clock),
            new LemonadeChatClient(new LemonadeChatHostOptions { ApiUrl = LemonadeAddress }));
        using var plain = OpenRouter(bare, clock);
        var turn = new ChatMessage(ChatRole.User, "hi");
        var options = new ChatOptions { ModelId = "z-ai/glm-5.2", Instructions = "be brief" };

        await routing.GetStreamingResponseAsync([turn], options).ToListAsync();
        await plain.GetStreamingResponseAsync([turn], options).ToListAsync();

        routed.CapturedBody.ShouldBe(bare.CapturedBody);
        routed.CapturedUri.ShouldBe(bare.CapturedUri);
    }

    [Fact]
    public async Task WithoutAKey_NoAuthorizationReachesTheHost()
    {
        var lemonade = new CapturingSseHandler();
        await using var agent = Agent(Routing(new CapturingSseHandler(), lemonade, apiKey: ""));

        await agent.RunStreamingAsync([Patched(LemonadeModel)]).ToListAsync();

        lemonade.CapturedAuthorization.ShouldBeNull();
    }

    [Fact]
    public async Task AnOpenRouterOverride_ReachesOpenRouterExactlyAsBefore()
    {
        var openRouter = new CapturingSseHandler();
        var lemonade = new CapturingSseHandler();
        await using var agent = Agent(Routing(openRouter, lemonade));

        await agent.RunStreamingAsync([Patched("z-ai/glm-5.2")]).ToListAsync();

        openRouter.CapturedUri!.ToString().ShouldStartWith("http://openrouter.test/api/v1/");
        var body = JsonNode.Parse(openRouter.CapturedBody!)!.AsObject();
        body["model"]!.GetValue<string>().ShouldBe("z-ai/glm-5.2");
        body["provider"]!["sort"]!.GetValue<string>().ShouldBe("latency");
        lemonade.CapturedBody.ShouldBeNull();
    }

    [Fact]
    public async Task AHostThatRefusesTheConnection_FailsTheTurnByNameAndNothingAnswersInstead()
    {
        var openRouter = new CapturingSseHandler();
        var lemonade = new ScriptedHandler(_ => throw new HttpRequestException("Connection refused (box.test:13305)"));
        await using var agent = Agent(Routing(openRouter, lemonade));

        var error = await Should.ThrowAsync<LemonadeChatHostException>(
            () => agent.RunStreamingAsync([Patched(LemonadeModel)]).ToListAsync().AsTask());

        error.Message.ShouldContain("Lemonade chat host");
        error.Message.ShouldContain(LemonadeAddress);
        TransientErrorFilter.IsTransientErrorMessage(error.Message).ShouldBeFalse();
        openRouter.CapturedBody.ShouldBeNull();
    }

    // The box has one LLM slot and answers a second request by closing the connection or with an
    // error; either way that turn fails once, and it is not sent again to the box or anywhere.
    [Fact]
    public async Task AHostThatAnswersAnError_FailsTheTurnOnceWithoutARetry()
    {
        var lemonade = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("model slot busy")
        });
        await using var agent = Agent(Routing(new CapturingSseHandler(), lemonade));

        var error = await Should.ThrowAsync<LemonadeChatHostException>(
            () => agent.RunStreamingAsync([Patched(LemonadeModel)]).ToListAsync().AsTask());

        error.Message.ShouldContain("503");
        lemonade.Requests.ShouldBe(1);
    }

    // The box replays no reasoning: a `reasoning` input item from an earlier turn — which the
    // adapter emits for reasoning text that carries its item id — is refused by the box's
    // backend, so it is not sent there. OpenRouter keeps receiving it as before.
    [Fact]
    public async Task ReasoningFromAnEarlierTurn_IsNotReplayedToTheHost()
    {
        var lemonade = new CapturingSseHandler();
        await using var agent = Agent(Routing(new CapturingSseHandler(), lemonade));
        var reasoning = new TextReasoningContent("thinking about it")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoningItemId"] = "rs_1" }
        };
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "hello"),
            new(ChatRole.Assistant, [reasoning]),
            new(ChatRole.Assistant, "Hello! How can I help?"),
            Patched(LemonadeModel)
        };

        await agent.RunStreamingAsync(history).ToListAsync();

        var input = JsonNode.Parse(lemonade.CapturedBody!)!["input"]!.AsArray();
        input.ShouldNotContain(i => i!["type"]!.GetValue<string>() == "reasoning");
        input.Select(i => i!["role"]?.GetValue<string>()).ShouldContain("assistant");
    }

    // The box answers a request its backend refused with HTTP 200 and an error event as the
    // whole stream; read as a reply that is an empty reply, with no toast for anyone.
    [Fact]
    public async Task AnErrorTheHostStreamsInsideA200_FailsTheTurnByName()
    {
        var lemonade = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                data: {"error":{"code":400,"message":"item['content'] is not an array","status_code":400,"type":"invalid_request_error"}}

                """, System.Text.Encoding.UTF8, "text/event-stream")
        });
        await using var agent = Agent(Routing(new CapturingSseHandler(), lemonade));

        var error = await Should.ThrowAsync<LemonadeChatHostException>(
            () => agent.RunStreamingAsync([Patched(LemonadeModel)]).ToListAsync().AsTask());

        error.Message.ShouldContain("item['content'] is not an array");
        error.Message.ShouldContain(LemonadeAddress);
    }

    // A connection the box drops is the kind of failure the SDK retries by default, and a retry
    // is a second turn sent to a box that just said no. One request, then the named error.
    [Fact]
    public async Task AConnectionTheHostDrops_IsNotRetried()
    {
        var lemonade = new ScriptedHandler(_ => throw new IOException("Connection reset by peer"));
        await using var agent = Agent(Routing(new CapturingSseHandler(), lemonade));

        await Should.ThrowAsync<LemonadeChatHostException>(
            () => agent.RunStreamingAsync([Patched(LemonadeModel)]).ToListAsync().AsTask());

        lemonade.Requests.ShouldBe(1);
    }

    // A timeout arrives as a cancellation, and WebChat's transient filter swallows the wording a
    // cancellation carries — so the named error must not carry it, or the person sees nothing.
    [Fact]
    public async Task AHostThatTimesOut_FailsWithWordingTheTransientFilterDoesNotSwallow()
    {
        var lemonade = new ScriptedHandler(_ => throw new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));
        await using var agent = Agent(Routing(new CapturingSseHandler(), lemonade));

        var error = await Should.ThrowAsync<LemonadeChatHostException>(
            () => agent.RunStreamingAsync([Patched(LemonadeModel)]).ToListAsync().AsTask());

        TransientErrorFilter.IsTransientErrorMessage(error.Message).ShouldBeFalse();
        error.Message.ShouldContain(LemonadeAddress);
    }

    // Discovery fails closed, so an outage of the box empties the offered list and every Lemonade
    // model becomes unoffered. Falling back to OpenRouter here would answer with the cloud a turn
    // the person addressed to their own machine, and tell them only in a log line. It fails
    // instead, named after the box so they know which one to look at.
    //
    // The refusal is only loud if it reaches the person. It is raised before any stream exists,
    // and the conversation group wraps enumeration in its error handling but not the call: thrown
    // at call time it is a "turn setup failed", which ends the group and answers nothing. So the
    // throw has to be deferred to enumeration — a property of the agent's streaming entry, not of
    // the turn — and this drives the real agent through the monitor with a channel so a change to
    // that entry, in this code or in the agent library's, fails here rather than in a silent chat.
    [Fact]
    public async Task ALemonadeRefusal_ReachesTheChannelAsAnErrorReply_NotAsAGroupTeardown()
    {
        var openRouter = new CapturingSseHandler();
        await using var agent = Agent(
            Routing(openRouter, new CapturingSseHandler()),
            offering: ["z-ai/glm-5.2"]);
        var channel = MonitorTestMocks.CreateChannel(messages: MonitorTestMocks.CreateChannelMessage() with
        {
            ConfigPatch = new AgentConfigPatch { Model = LemonadeModel }
        });
        var monitor = new ChatMonitor(
            [channel],
            new FakeAgentFactory(agent),
            MonitorTestMocks.CreateThreadResolver(),
            NoOpMetricsPublisher.Instance,
            null,
            new Mock<ILogger<ChatMonitor>>().Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        var error = channel.SentReplies.Single(r => r.ContentType == ReplyContentType.Error);
        error.Content.ShouldContain(LemonadeAddress);
        error.Content.ShouldContain(LemonadeModelId.Bare(LemonadeModel));
        TransientErrorFilter.IsTransientErrorMessage(error.Content).ShouldBeFalse();
        channel.SentReplies.ShouldContain(r => r.ContentType == ReplyContentType.StreamComplete && r.IsComplete);
        openRouter.CapturedBody.ShouldBeNull();
    }

    // The scoping guard. Model-override resolution shares its rejection path with reasoning
    // effort, and widening the throw to either of these would turn every client with a drifted
    // model list into failed turns.
    [Fact]
    public async Task AHostedModelTheAgentDoesNotOffer_StillFallsBackQuietlyToTheAgentsOwn()
    {
        var openRouter = new CapturingSseHandler();
        await using var agent = Agent(
            Routing(openRouter, new CapturingSseHandler()),
            offering: ["z-ai/glm-5.2"]);

        await agent.RunStreamingAsync([Patched("some/unoffered-model")]).ToListAsync();

        JsonNode.Parse(openRouter.CapturedBody!)!["model"]!.GetValue<string>().ShouldBe("configured/model");
    }

    [Fact]
    public async Task AnUnrecognisedReasoningEffort_StillFallsBackQuietlyToTheAgentsOwn()
    {
        var openRouter = new CapturingSseHandler();
        await using var agent = Agent(Routing(openRouter, new CapturingSseHandler()));

        var message = new ChatMessage(ChatRole.User, "hi");
        message.SetConfigPatch(new AgentConfigPatch { ReasoningEffort = "enormous" });
        await agent.RunStreamingAsync([message]).ToListAsync();

        JsonNode.Parse(openRouter.CapturedBody!)!["reasoning"]!["effort"]!.GetValue<string>().ShouldBe("high");
    }

    // Provider routing is OpenRouter's: the box has no providers to choose among, so a turn that
    // asks for a response format reaches it with the format and without the routing it asks for.
    [Fact]
    public async Task ALemonadeTurnWithAResponseFormat_ReachesTheHostWithTheFormatAndNoProviderNode()
    {
        var lemonade = new CapturingSseHandler();
        await using var agent = Agent(Routing(new CapturingSseHandler(), lemonade));

        var message = Patched(LemonadeModel);
        message.SetResponseFormat(new ResponseFormat
        {
            Name = "meal_estimate",
            Schema = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                """{"type":"object","properties":{},"required":[],"additionalProperties":false}""")
        });
        await agent.RunStreamingAsync([message]).ToListAsync();

        var body = JsonNode.Parse(lemonade.CapturedBody!)!.AsObject();
        body["text"]!["format"]!["name"]!.GetValue<string>().ShouldBe("meal_estimate");
        body.ContainsKey("provider").ShouldBeFalse();
    }

    private static HostRoutingChatClient Routing(
        HttpMessageHandler openRouter, HttpMessageHandler lemonade, string? apiKey = null) =>
        new(
            OpenRouter(openRouter),
            new LemonadeChatClient(
                new LemonadeChatHostOptions { ApiUrl = LemonadeAddress, ApiKey = apiKey },
                transportHandler: lemonade));

    private static OpenRouterChatClient OpenRouter(HttpMessageHandler handler, TimeProvider? clock = null) =>
        new(
            "http://openrouter.test/api/v1", "or-key", "configured/model",
            sessionId: "session-1",
            timeProvider: clock,
            providerRouting: new ProviderRouting { Sort = ProviderSort.Latency },
            transportHandler: handler);

    private static McpAgent Agent(
        IChatClient client, IMetricsPublisher? metrics = null, IReadOnlyList<string>? offering = null) =>
        new(
            TestAgentSpec.Default with
            {
                UserId = "fran",
                Model = "configured/model",
                ReasoningEffort = "high",
                PatchableModels = new FixedPatchableModelSource(
                    offering ?? ["z-ai/glm-5.2", LemonadeModel]),
                LemonadeHostAddress = LemonadeAddress
            },
            client,
            new Mock<IThreadStateStore>().Object,
            metrics ?? NoOpMetricsPublisher.Instance,
            TimeProvider.System,
            [AIFunctionFactory.Create(() => "pong", "ping")],
            []);

    private static ChatMessage Patched(string model)
    {
        var message = new ChatMessage(ChatRole.User, "hi");
        message.SetConfigPatch(new AgentConfigPatch { Model = model });
        return message;
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(respond(request));
        }
    }
}