using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Extensions;
using Domain.Prompts;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Infrastructure.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.Infrastructure.Agents.ChatClients;

namespace Tests.Unit.Infrastructure.Agents;

// Whether file_read plays a sound to the model turns on who answers the turn's next request: OpenRouter
// takes sound and a household's ChatGPT plan does not, though the model is the same.
public sealed class MultiAgentFactorySoundTests
{
    private const string Astra = "openai/gpt-6.3-astra";
    private const string Household = "0123456789abcdef0123456789abcdef";

    private readonly ChatGptPlanSessions _plans = new(
        Mock.Of<IChatGptPlanTokens>(), new ChatGptPlanOptions { ApiUrl = "https://openai.test/v1/" }, new FakeTimeProvider());

    [Fact]
    public void AModelThatHears_IsPlayedSoundThroughOpenRouter() =>
        Support(Spec(plan: null)).ModelAcceptsAudio().ShouldBeTrue();

    [Fact]
    public void TheSameModel_IsPlayedNoneWhileThePlanAnswers()
    {
        var support = Support(Spec(new ChatGptPlan("connection-1", [new("gpt-6.3-astra")])));

        support.ModelAcceptsAudio().ShouldBeFalse();

        _plans.Pause("connection-1", "wait");
        support.ModelAcceptsAudio().ShouldBeTrue();
    }

    [Fact]
    public void AModelThePlanDoesNotServe_IsPlayedSound() =>
        Support(Spec(new ChatGptPlan("connection-1", [new("gpt-6-luna")]))).ModelAcceptsAudio().ShouldBeTrue();

    // The sound goes to OpenRouter alone, on the household's key: the conversation stays with the plan, and
    // the request is counted as its own and as no round of it.
    [Fact]
    public async Task ASoundWrittenDown_IsAskedOfOpenRouterInARequestOfItsOwn_AndCounted()
    {
        var usages = new Mock<IConversationUsages>();
        _services.Setup(sp => sp.GetService(typeof(IConversationUsages))).Returns(usages.Object);
        _services.Setup(sp => sp.GetService(typeof(ModelTransport))).Returns(new ModelTransport(_wire));
        var spec = Spec(new ChatGptPlan("connection-1", [new("gpt-6.3-astra")])) with { OwnHistory = "agent-key:7:1" };

        var heard = await Support(spec).Listener()!.WriteDownAsync([1, 2, 3], 0, default);

        heard.ShouldNotBeNullOrEmpty();
        var body = _wire.Bodies.ShouldHaveSingleItem();
        body["model"]!.GetValue<string>().ShouldBe("openai/hears");
        body["max_output_tokens"]!.GetValue<int>().ShouldBe(700);
        body["reasoning"]!["effort"]!.GetValue<string>().ShouldBe("low");
        var parts = body["input"]!.AsArray().ShouldHaveSingleItem()!["content"]!.AsArray();
        parts.Select(p => p!["type"]!.GetValue<string>()).ShouldBe(["input_text", "input_audio"]);
        parts[1]!["input_audio"]!["data"]!.GetValue<string>().ShouldBe(Convert.ToBase64String([1, 2, 3]));
        usages.Verify(u => u.CountAsync(
            "agent-key:7:1", It.Is<RequestUsage>(r => r.Context == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    // Writing a sound down is no fallback (user's decision, 2026-12-24): an owner who keeps OpenRouter from
    // answering for OpenAI's models still has it heard there, and no turn is played one the plan cannot take,
    // though the plan is at its limit.
    [Fact]
    public async Task WithOpenRouterKeptFromAnswering_ASoundIsStillWrittenDown_AndNeverPlayed()
    {
        _services.Setup(sp => sp.GetService(typeof(ModelTransport))).Returns(new ModelTransport(_wire));
        var support = Support(Spec(new ChatGptPlan("connection-1", [new("gpt-6.3-astra")]) { AllowsOpenRouter = false }));

        support.ModelAcceptsAudio().ShouldBeFalse();
        _plans.Pause("connection-1", "wait");
        support.ModelAcceptsAudio().ShouldBeFalse();
        support.ModelAcceptsVideo().ShouldBeFalse();

        (await support.Listener()!.WriteDownAsync([1, 2, 3], 0, default)).ShouldNotBeNullOrEmpty();
        _wire.Bodies.ShouldHaveSingleItem()["model"]!.GetValue<string>().ShouldBe("openai/hears");
    }

    // Asked for a built app's turn, it is the app's as the rest of the turn is.
    [Fact]
    public async Task ASoundWrittenDownForAnApp_IsBilledToTheApp()
    {
        _services.Setup(sp => sp.GetService(typeof(ModelTransport))).Returns(new ModelTransport(_wire));
        List<MetricEvent> told = [];
        var publisher = new Mock<IMetricsPublisher>();
        publisher.Setup(p => p.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(told.Add);
        var asked = new ChatMessage(ChatRole.User, "what is said in it?");
        asked.SetAppTurn(new AppTurn { AppId = "recorder", Instructions = "Answer the app." });
        var listener = Support(Spec(plan: null), publisher: publisher.Object).Listener;

        await Turn.InAsync([asked], () => listener()!.WriteDownAsync([1, 2, 3], 0, default));

        told.OfType<TokenUsageEvent>().ShouldHaveSingleItem().AppId.ShouldBe("recorder");
    }

    // Stands for the tool loop, whose call is what a tool reads its turn off.
    private sealed class Turn() : FunctionInvokingChatClient(Mock.Of<IChatClient>())
    {
        private static readonly ChatOptions _turn = new()
        {
            AdditionalProperties = new()
            {
                [ConversationContextMeta.OptionsKey] = new ConversationContext("jonas", "7:1", "fran", new ReplyTarget("apps", "7:1"))
            }
        };

        public static async Task InAsync(IList<ChatMessage> messages, Func<Task> call)
        {
            CurrentContext = new FunctionInvocationContext { Messages = messages, Options = _turn };
            await call();
        }
    }

    // A turn on the household's own box sends nothing out of it, and a household OpenRouter is not paid for
    // has nobody to ask.
    [Fact]
    public void NobodyListens_ForATurnOnTheBox_OrWithNoKey_OrWithNoModelNamed()
    {
        Support(Spec(plan: null)).Listener().ShouldNotBeNull();

        Support(Spec(plan: null, model: LemonadeModelId.Namespaced("local"))).Listener().ShouldBeNull();
        Support(Spec(plan: null), apiKey: "").Listener().ShouldBeNull();
        Support(Spec(plan: null), listens: "").Listener().ShouldBeNull();
    }

    private readonly Mock<IServiceProvider> _services = new();
    private readonly RecordingResponsesHandler _wire = new();

    private ReadImageSupport Support(AgentSpec spec, string apiKey = "key", string listens = "openai/hears", IMetricsPublisher? publisher = null)
    {
        _services.Setup(sp => sp.GetService(typeof(ChatGptPlanSessions))).Returns(_plans);
        return new MultiAgentFactory(
                _services.Object,
                Mock.Of<IAgentDefinitionProvider>(),
                new OpenRouterConfig
                {
                    ApiUrl = "http://openrouter.invalid/api/v1", ApiKey = apiKey,
                    SoundListening = new SoundListeningSettings { Model = listens, MaxOutputTokens = 700 }
                },
                Mock.Of<IDomainToolRegistry>())
            .BuildReadImageSupport(spec, publisher ?? NoOpMetricsPublisher.Instance);
    }

    private static AgentSpec Spec(ChatGptPlan? plan, string model = Astra) => new()
    {
        AgentId = "jonas", DisplayName = "Jonas", PromptName = "jonas", Description = "", MetricsAgentName = "jonas",
        RoutingSessionId = "7:1", ConversationId = "7:1", UserId = "fran", Model = model, TenantId = Household, Plan = plan,
        McpServerEndpoints = [], WithheldTools = new HashSet<string>(), EnabledFeatures = [],
        FilesystemEnabledTools = new HashSet<string>(), WhitelistPatterns = [], PromptSections = [], KeepsHistory = false,
        PatchableModels = Mock.Of<IPatchableModelSource>()
    };
}