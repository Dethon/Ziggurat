using System.ClientModel;
using System.Collections.Concurrent;
using System.Net;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Domain.Exceptions;
using Domain.Judgments;
using Domain.Memory;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Memory;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Tests.Unit.Infrastructure.Agents.ChatClients;
using Tests.Unit.Judgments;
using static Tests.Unit.Infrastructure.Agents.ChatClients.ScriptedResponses;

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

    [Fact]
    public async Task ACall_IsWaitedOnForAsLongAsItsClientsAreTold()
    {
        var host = new ScriptedResponses(Silent(Word("Once ")), Whole(Word("upon a time."), Completed()));
        var clients = new PaidChatClients(
            "http://openrouter.test/api/v1", "deployment-key", "m", _metrics, transportHandler: host, answerWithin: TimeSpan.FromMilliseconds(500));

        var reply = await clients.For(ModelPayer.Deployment)
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hola")]).WaitAsync(TimeSpan.FromSeconds(60));

        reply.Text.ShouldBe("Once upon a time.");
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

    // A household whose turns its plan pays for asks OpenRouter nothing but this: nobody else would tell its
    // owner that the key is dead. Once for as long as it stays so, and again when it is refused anew.
    [Fact]
    public async Task AHouseholdsKeyRefused_IsToldToItsOwner_OnceForAsLongAsItIs()
    {
        var reports = new Reports();
        var clients = new PaidChatClients(_model.ApiUrl, "deployment-key", "m", _metrics, reports: reports);
        var payer = new ModelPayer(Household, new ModelKey("household-key"));

        _model.Refuse(HttpStatusCode.Unauthorized);
        await Should.ThrowAsync<TurnRefusedException>(() => AskAsync(clients, payer));
        await Should.ThrowAsync<TurnRefusedException>(() => AskAsync(clients, payer));
        await Should.ThrowAsync<ClientResultException>(() => AskAsync(clients, new ModelPayer(Household, null)));
        await reports.ToldAsync(1);

        _model.Refuse(0);
        await AskAsync(clients, payer);
        _model.Refuse(HttpStatusCode.Unauthorized);
        await Should.ThrowAsync<TurnRefusedException>(() => AskAsync(clients, payer));
        await reports.ToldAsync(2);
    }

    // The night's requests have no turn behind them to say whose they are.
    [Fact]
    public async Task ANightsDreaming_IsBilledToThePersonWhoseMemoriesTheyAre()
    {
        _model.Script(FakeOpenRouter.Saying("""{"decisions": []}"""), FakeOpenRouter.Saying("""{"summary": "Works at Contoso."}"""));
        var clients = new PaidChatClients(_model.ApiUrl, "deployment-key", "m", _metrics);
        var consolidator = new OpenRouterMemoryConsolidator(
            new SideRequests(clients.For),
            new MemoryJudge(StubJudge.Absent(AbsenceReason.Unconfigured), new MemoryJudgmentSettings(), TimeProvider.System));
        MemoryEntry[] memories = [Memory("mem_1", "Works at Contoso"), Memory("mem_2", "Works for Contoso")];
        var payer = new ModelPayer(Household, null);

        await consolidator.ConsolidateAsync(memories, payer, CancellationToken.None);
        await consolidator.SynthesizeProfileAsync("fran", memories, payer, CancellationToken.None);

        var billed = _metrics.Published.OfType<TokenUsageEvent>().ToList();
        billed.Count.ShouldBe(2);
        billed.ShouldAllBe(e => e.UserId == "fran" && e.Sender == "fran");
        // Whose they are is told to the ledger, not to the model.
        _model.Requests.ShouldAllBe(request => !request.Body.ToJsonString().Contains("fran"));
    }

    private static Task<ChatResponse> AskAsync(PaidChatClients clients, ModelPayer payer) =>
        clients.For(payer).GetResponseAsync([new ChatMessage(ChatRole.User, "hola")]);

    private static MemoryEntry Memory(string id, string content) => new()
    {
        Id = id,
        UserId = "fran",
        Category = MemoryCategory.Fact,
        Content = content,
        Importance = 0.8,
        Confidence = 0.9,
        CreatedAt = DateTimeOffset.UnixEpoch,
        LastAccessedAt = DateTimeOffset.UnixEpoch
    };

    private sealed class Reports : IHouseholdKeyReports
    {
        private readonly ConcurrentQueue<string> _households = new();

        public Task OpenRouterKeyRefusedAsync(string householdId, CancellationToken ct)
        {
            _households.Enqueue(householdId);
            return Task.CompletedTask;
        }

        // Told on its own time: what waits for it is this.
        public async Task ToldAsync(int times)
        {
            await Eventually.Until(() => _households.Count >= times, "the owner to be told");
            _households.ShouldBe(Enumerable.Repeat(Household, times));
        }
    }

    private sealed class Tokens : IChatGptPlanTokens
    {
        public Task<ChatGptPlanToken?> ChatGptPlanTokenAsync(string householdId, string? refused, CancellationToken ct) =>
            Task.FromResult<ChatGptPlanToken?>(new ChatGptPlanToken("c", "plan-token", 3600));
    }
}