using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Prompts;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;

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

    private ReadImageSupport Support(AgentSpec spec)
    {
        var services = new Mock<IServiceProvider>();
        services.Setup(sp => sp.GetService(typeof(ChatGptPlanSessions))).Returns(_plans);
        return new MultiAgentFactory(
                services.Object,
                Mock.Of<IAgentDefinitionProvider>(),
                new OpenRouterConfig { ApiUrl = "http://openrouter.invalid/api/v1", ApiKey = "key" },
                Mock.Of<IDomainToolRegistry>())
            .BuildReadImageSupport(spec);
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