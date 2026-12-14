using Domain.DTOs;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Memory;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Integration.Memory;

// Memory's models — extraction and dreaming — are asked through one client per payer: what reaches
// OpenRouter carries the household's own key, or the deployment's for the home and for nobody, and
// what it cost is counted under the household it was for.
public sealed class PaidChatClientsTests : IAsyncLifetime
{
    private const string Household = "0123456789abcdef0123456789abcdef";

    private FakeOpenRouter _model = null!;
    private readonly RecordingMetricsPublisher _metrics = new();

    public async Task InitializeAsync() => _model = await FakeOpenRouter.StartAsync();

    public async Task DisposeAsync() => await _model.DisposeAsync();

    [Fact]
    public async Task AHouseholdsCall_IsSentWithItsKeyAndCountedUnderIt()
    {
        var clients = new PaidChatClients(_model.ApiUrl, "deployment-key", "m", _metrics);

        await clients.For(new ModelPayer(Household, new ModelKey("household-key")))
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hola")]);

        _model.Requests.ShouldHaveSingleItem().Authorization.ShouldBe("Bearer household-key");
        _metrics.Published.OfType<TokenUsageEvent>().ShouldHaveSingleItem().TenantId.ShouldBe(Household);
    }

    [Fact]
    public async Task ACallNamingNoKey_IsSentWithTheDeploymentsKey()
    {
        var clients = new PaidChatClients(_model.ApiUrl, "deployment-key", "m", _metrics);

        await clients.For(new ModelPayer(Household, null)).GetResponseAsync([new ChatMessage(ChatRole.User, "hola")]);
        await clients.For(ModelPayer.Deployment).GetResponseAsync([new ChatMessage(ChatRole.User, "hola")]);

        _model.Requests.ShouldAllBe(request => request.Authorization == "Bearer deployment-key");
        _metrics.Published.OfType<TokenUsageEvent>().Select(e => e.TenantId).ShouldBe([Household, null]);
    }

    // Memory of a household with a ChatGPT plan is paid for as its turns are: on the plan where it serves
    // the model, and where there is no key besides, on a model the plan does serve.
    [Theory]
    [InlineData("openai/gpt-6-luna", "deployment-key", true)]
    [InlineData("m", "deployment-key", false)]
    [InlineData("m", "", true)]
    public async Task APlanHoldersCall_IsPaidForByThePlanWhereItCanBe(string model, string deploymentKey, bool plan)
    {
        await using var openAi = await FakeOpenRouter.StartAsync();
        var clients = new PaidChatClients(_model.ApiUrl, deploymentKey, model, _metrics,
            plans: new ChatGptPlanSessions(new Tokens(), new ChatGptPlanOptions { ApiUrl = openAi.ApiUrl }, TimeProvider.System),
            configured: ["z-ai/glm-5.2", "openai/gpt-6-luna"]);

        await clients.For(new ModelPayer(Household, null, new ChatGptPlan("c", [new("gpt-6-luna")])))
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hola")]);

        (plan ? _model : openAi).Requests.ShouldBeEmpty();
        (plan ? openAi : _model).Requests.ShouldHaveSingleItem().Body["model"]!.GetValue<string>().ShouldBe(plan ? "gpt-6-luna" : "m");
        _metrics.Published.OfType<TokenUsageEvent>().ShouldHaveSingleItem().TenantId.ShouldBe(Household);
    }

    private sealed class Tokens : IChatGptPlanTokens
    {
        public Task<ChatGptPlanToken?> ChatGptPlanTokenAsync(string householdId, string? refused, CancellationToken ct) =>
            Task.FromResult<ChatGptPlanToken?>(new ChatGptPlanToken("c", "plan-token", 3600));
    }
}