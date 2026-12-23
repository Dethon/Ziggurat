using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Prompts;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Metrics;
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

    private ReadImageSupport Support(AgentSpec spec, string apiKey = "key", string listens = "openai/hears")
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
            .BuildReadImageSupport(spec, NoOpMetricsPublisher.Instance);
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