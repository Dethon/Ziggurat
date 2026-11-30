using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Domain.Exceptions;
using Domain.Judgments;
using Domain.Memory;
using Domain.Monitor;
using Domain.Prompts;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Skills;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Domain.Tools.Memory;
using Domain.Tools.Scheduling.Vfs;
using Domain.Tools.SubAgents;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Infrastructure.Memory;
using Infrastructure.StateManagers;
using Infrastructure.Utils;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;
using Tests.Unit.Domain;
using Tests.Unit.Domain.Skills;

namespace Tests.Integration.Agents;

// A built app's ask, as the agent runs it: a message on the deployment's `apps` channel carrying the app
// turn, handed to the monitor with the household's agents built by the real factory against the fake
// model, a real server dialled, the real recall hook and a skill judge. The same person's ordinary turn
// with the same agent, beside it, sends everything the ask must not — the persona, every kind of tool,
// the skills, a recall block — so each absence below is one that could have been there.
public sealed class AppTurnAgentTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string Household = "fedcba9876543210fedcba9876543210";
    private const string Instructions = "You are the carb estimator of this app. Answer with the grams of carbohydrate.";
    private const string AskText = "How many carbs in a slice of bread?";
    private const string ChatText = "What did I eat yesterday?";
    private const string Remembered = "Prefers answers in grams";
    private const string PatchableModel = "z-ai/glm-5.3-flash";

    private static readonly Account _viewer = new(Household, "0123456789abcdef0123456789abcdef");

    private static readonly AppTurn _app = new() { AppId = "a1b2c3d4e5f6", Instructions = Instructions };

    private FakeOpenRouter _model = null!;
    private SugaryServer _server = null!;
    private readonly KitCalls _kitCalls = new();
    private RunningServer _kit = null!;

    // Another server of the household's own, only where a case starts it.
    private readonly EveryOperationMount.Calls _shelfCalls = new();
    private RunningServer? _shelf;

    private readonly List<MetricEvent> _published = [];
    private readonly MemoryExtractionQueue _extractions = new();
    private readonly Mock<IEmbeddingService> _embeddings = new();
    private const string Answered = "Nothing was done: nobody here may approve that.";

    // What the person answers a question on their own chat.
    private ToolApprovalResult _personAnswers = ToolApprovalResult.Approved;

    private readonly ScriptedJudge _judge = new(_ => new JudgmentOutcome.Absent(AbsenceReason.Error));

    // The household's features: the apps feature on, unless a case turns it off.
    private FeaturesSection _features = new() { Apps = true };

    public async Task InitializeAsync()
    {
        _model = await FakeOpenRouter.StartAsync();
        _server = await SugaryServer.StartAsync();
        _kit = await InMemoryMcpServer.StartAsync(services =>
        {
            services.AddSingleton(_kitCalls);
            services.AddSingleton(new MachineMount(_kitCalls));
            services.AddSingleton(new ScheduleMount(_kitCalls));
            services.AddSingleton(new TimersMount(_kitCalls));
            services.AddSingleton(new HomeMount(_kitCalls));
            services.AddToolServer(new KitSettings())
                .WithTools<KitTools>()
                .AddFileSystemTools<MachineMount>()
                .AddFileSystemResource<MachineMount>()
                .AddFileSystemTools<ScheduleMount>()
                .AddFileSystemResource<ScheduleMount>()
                .AddFileSystemTools<TimersMount>()
                .AddFileSystemResource<TimersMount>()
                .AddFileSystemTools<HomeMount>()
                .AddFileSystemResource<HomeMount>();
        });
    }

    public async Task DisposeAsync()
    {
        await (_shelf?.DisposeAsync() ?? ValueTask.CompletedTask);
        await _kit.DisposeAsync();
        await _server.DisposeAsync();
        await _model.DisposeAsync();
    }

    [Fact]
    public async Task AnAsk_IsSentTheAppsInstructions_WithNoPersona_NoTools_NoSkills_AndNoMemory()
    {
        var (apps, chat) = await RunAsync(Ask(), Chat());

        var ordinary = RequestFor(ChatText);
        ordinary.SystemPrompt.ShouldNotBeNull().ShouldContain("You are Jonas.");
        ordinary.SystemPrompt.ShouldContain("ALWAYS-SIGN-AS-JONAS");
        ordinary.SystemPrompt.ShouldContain("## Memory System");
        ordinary.SystemPrompt.ShouldContain("## Subagent Delegation");
        ordinary.SystemPrompt.ShouldContain("`/sugary`");
        ordinary.SystemPrompt.ShouldContain("<skill>");
        ordinary.SystemPrompt.ShouldContain("## User Context");
        ordinary.SystemPrompt.ShouldContain("VOICE RULES");
        ordinary.Body.ToJsonString().ShouldContain("Offline household servers: vault.");
        ordinary.ToolNames.ShouldContain(SkillLoadTool.Name);
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__filesystem__", StringComparison.Ordinal));
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__memory__", StringComparison.Ordinal));
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__subagents__", StringComparison.Ordinal));
        ordinary.Body.ToJsonString().ShouldContain(Remembered);

        var ask = RequestFor(AskText);
        var prompt = ask.SystemPrompt.ShouldNotBeNull();
        prompt.ShouldStartWith(CoreDirectivePrompt.Instructions);
        prompt.ShouldContain(Instructions);
        prompt.ShouldContain("Today is");
        prompt.ShouldNotContain("You are Jonas");
        prompt.ShouldNotContain("ALWAYS-SIGN-AS-JONAS");
        prompt.ShouldNotContain("## Memory System");
        prompt.ShouldNotContain("## Subagent Delegation");
        prompt.ShouldNotContain("## User Context");
        prompt.ShouldNotContain("VOICE RULES");
        prompt.ShouldNotContain("`/sugary`");
        prompt.ShouldNotContain("<skill>");
        prompt.ShouldNotContain("load_skill");
        (ask.Body["tools"] as JsonArray ?? []).ShouldBeEmpty($"tools went out: {ask.Body["tools"]?.ToJsonString()}");
        ask.Body.ToJsonString().ShouldNotContain(Remembered);
        ask.Body.ToJsonString().ShouldNotContain("Offline household servers");

        // Answered on its own channel, and nowhere else.
        string.Concat(apps.SentReplies.Where(r => r.TurnKey == "ask-turn").Select(r => r.Content)).ShouldNotBeEmpty();
        apps.SentReplies.Last().ContentType.ShouldBe(ReplyContentType.StreamComplete);
        chat.CreatedConversations.ShouldBeEmpty();

        // Recalled for and extracted from the ordinary turn alone; no judge asked which skill the ask needs.
        _embeddings.Verify(e => e.GenerateEmbeddingAsync(It.Is<string>(s => s.Contains(AskText)), It.IsAny<CancellationToken>()), Times.Never);
        _extractions.Complete();
        (await _extractions.ReadAllAsync(CancellationToken.None).ToListAsync())
            .ShouldHaveSingleItem().ConversationId.ShouldBe("chat-1");
        _judge.Asked.Select(r => r.Caller.ConversationId).ShouldBe(["chat-1"]);
    }

    // An ask declaring none of the agent's servers dials none: a server of the agent's that cannot be
    // reached costs it nothing.
    [Fact]
    public async Task AnAsk_DialsNoneOfTheAgentsServers_SoOneThatIsDownCostsItNothing()
    {
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [DeadEnd.Url("/mcp")] }, Ask());

        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
        string.Concat(apps.SentReplies.Select(r => r.Content)).ShouldNotBeEmpty();
        RequestFor(AskText).SystemPrompt.ShouldNotBeNull().ShouldContain(Instructions);
    }

    // What the ask cost is the household's, under the person who asked, on the apps channel and naming the app.
    [Fact]
    public async Task AnAsksUsage_IsCountedOnTheAppsChannel_UnderTheViewer_NamingTheApp()
    {
        await RunAsync(Ask());

        var usage = Published.OfType<TokenUsageEvent>().ShouldHaveSingleItem();
        usage.Channel.ShouldBe(AppChannels.Apps);
        usage.AppId.ShouldBe(_app.AppId);
        usage.UserId.ShouldBe(_viewer.UserId);
        usage.TenantId.ShouldBe(Household);
        usage.AgentId.ShouldBe("jonas");
    }

    [Fact]
    public async Task AnOrdinaryTurnsUsage_NamesItsChannel_AndNoApp()
    {
        await RunAsync(Chat());

        var usage = Published.OfType<TokenUsageEvent>().ShouldHaveSingleItem();
        usage.Channel.ShouldBe(ChannelIds.SignalR);
        usage.AppId.ShouldBeNull();
    }

    // The servers an ask may use are the building agent's that the app declared: their tools, mounts,
    // skills and prompts, and nothing else of the agent — no workers, no memory, no undeclared server. A
    // declared server the agent does not dial is simply absent. The servers are each ask's own: a later ask
    // on the same conversation declaring fewer is offered fewer, and one declaring none is offered nothing.
    [Fact]
    public async Task EachAsk_IsOfferedOnlyItsDeclaredServers_AndALaterAskWithFewerIsOfferedFewer()
    {
        var (apps, _) = await RunAsync(
            Jonas() with { McpServerEndpoints = [_server.Endpoint, KitName, "vault"] },
            Chat(),
            Ask("Both servers", [KitName, "sugary", "vault", "not-the-agents"], "ask-a"),
            Ask("The kit alone", [KitName], "ask-b"),
            Ask("Nothing at all", [], "ask-c"));

        var ordinary = RequestFor(ChatText);
        ordinary.SystemPrompt.ShouldNotBeNull().ShouldContain("`/sugary`");
        ordinary.ToolNames.ShouldContain($"mcp__{Kit}__whoami");
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__memory__", StringComparison.Ordinal));
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__subagents__", StringComparison.Ordinal));

        var both = RequestFor("Both servers");
        both.ToolNames.ShouldContain($"mcp__{Kit}__whoami");
        both.ToolNames.ShouldContain(n => n.StartsWith("domain__filesystem__", StringComparison.Ordinal));
        both.ToolNames.ShouldContain(SkillLoadTool.Name);
        both.ToolNames.ShouldNotContain(n => n.StartsWith("domain__memory__", StringComparison.Ordinal));
        both.ToolNames.ShouldNotContain(n => n.StartsWith("domain__subagents__", StringComparison.Ordinal));
        var bothPrompt = both.SystemPrompt.ShouldNotBeNull();
        bothPrompt.ShouldContain("`/machine`");
        bothPrompt.ShouldContain("`/sugary`");
        bothPrompt.ShouldContain("<skill>");
        bothPrompt.ShouldContain(Instructions);
        bothPrompt.ShouldNotContain("You are Jonas");
        bothPrompt.ShouldNotContain("## Memory System");
        bothPrompt.ShouldNotContain("## Subagent Delegation");
        // A declared household server that is offline is named so, as on any turn.
        both.Body.ToJsonString().ShouldContain("Offline household servers: vault.");

        var kit = RequestFor("The kit alone");
        kit.ToolNames.ShouldContain($"mcp__{Kit}__whoami");
        kit.ToolNames.ShouldContain(n => n.StartsWith("domain__filesystem__", StringComparison.Ordinal));
        kit.ToolNames.ShouldNotContain(SkillLoadTool.Name);
        var kitPrompt = kit.SystemPrompt.ShouldNotBeNull();
        kitPrompt.ShouldContain("`/machine`");
        kitPrompt.ShouldNotContain("`/sugary`");
        kitPrompt.ShouldNotContain("<skill>");
        kit.Body.ToJsonString().ShouldNotContain("Offline household servers");

        var none = RequestFor("Nothing at all");
        (none.Body["tools"] as JsonArray ?? []).ShouldBeEmpty($"tools went out: {none.Body["tools"]?.ToJsonString()}");
        none.SystemPrompt.ShouldNotBeNull().ShouldNotContain("`/machine`");

        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
    }

    // Nothing an ask calls may be put to anybody: a call that would be asked — by the whitelist, the exec
    // screen (Jev's verdict missing on a person's own machine) or because it acts as the person on a site —
    // is refused at once, never sent to the anchor and never offered elsewhere. The same three calls on the
    // person's own turn are each asked.
    [Fact]
    public async Task ACallThatWouldBeAsked_IsRefusedAtOnce_AndPutToNobody()
    {
        ScriptTheAskedCalls();
        var (_, ownChat) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Chat());

        ownChat.AskedApprovals.SelectMany(a => a.Requests).Select(r => r.ToolName)
            .ShouldBe([$"mcp__{Kit}__unlock_door", $"mcp__{Kit}__browse", "domain__filesystem__exec"]);
        _kitCalls.Ran.ShouldBe(["unlock_door", "browse", "exec"]);
        _kitCalls.Clear();

        ScriptTheAskedCalls(answeringEach: true);
        var (apps, chat) = await RunAsync(
            Jonas() with { McpServerEndpoints = [KitName] },
            Ask("Unlock the door", [KitName], "ask-a"),
            Ask("Read my bank page", [KitName], "ask-b"),
            Ask("Run it on my laptop", [KitName], "ask-c"));

        _kitCalls.Ran.ShouldBeEmpty();
        // Each scripted call was offered and made: a call to a tool the ask lacked would end it in an error.
        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
        apps.AskedApprovals.ShouldBeEmpty();
        apps.OfferedApprovals.ShouldBeEmpty();
        apps.NotifyAutoApprovedCalls.ShouldBeEmpty();
        chat.AskedApprovals.ShouldBeEmpty();
        chat.OfferedApprovals.ShouldBeEmpty();
        // Each ask went on past its refused call to an answer, and the exec screen was asked of the third.
        apps.SentReplies.Where(r => r.ContentType == ReplyContentType.StreamComplete).Select(r => r.TurnKey)
            .ShouldBe(["ask-a", "ask-b", "ask-c"]);
        AnswerOf(apps, "ask-a").ShouldBe(Answered);
        AnswerOf(apps, "ask-b").ShouldBe(Answered);
        AnswerOf(apps, "ask-c").ShouldBe(Answered);
        _judge.Asked.ShouldContain(r => r.Caller.ConversationId == "ask-1");
    }

    // A call that never asks runs, as the person viewing the app: the call token the server verified names
    // them. Nothing tells the apps channel it was approved, since nobody there is watching a conversation.
    [Fact]
    public async Task ACallThatNeverAsks_Runs_ActingAsTheViewer()
    {
        _model.Script(FakeOpenRouter.CallingToolNamed("whoami", "{}"));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Ask("Who am I?", [KitName], "ask-a"));

        _kitCalls.Ran.ShouldBe(["whoami"]);
        _kitCalls.Callers.ShouldBe([_viewer.UserId]);
        _model.Requests.Last().ToolOutputs.ShouldHaveSingleItem().ShouldContain(_viewer.UserId);
        apps.NotifyAutoApprovedCalls.ShouldBeEmpty();
        apps.AskedApprovals.ShouldBeEmpty();
    }

    // A provider refusing an ask's request for its schema — a strict schema it does not support — fails the turn
    // as that refusal, with the provider's own reason, in the Error the apps channel is sent: the apps server
    // answers it as no retry and shows the author the reason on the preview alone (AppAsks.Failed), so a check
    // can say what to fix. A refusal of a request with no schema, or any other status, is the failure it was.
    [Theory]
    [InlineData(System.Net.HttpStatusCode.BadRequest, true, true)]
    [InlineData(System.Net.HttpStatusCode.BadRequest, false, false)]
    [InlineData(System.Net.HttpStatusCode.NotFound, true, false)]
    public async Task AProviderRefusingAnAsk_FailsItWithTheProvidersOwnReason_AsTheSchemasRefusalOnlyWhenItIsOne(
        System.Net.HttpStatusCode status, bool withSchema, bool schemaRefused)
    {
        const string reason = "Invalid schema for response_format 'carbs': 'minimum' is not supported";
        _model.Refuse(status, reason);

        var ask = Ask(turnKey: "ask-a");
        var (apps, _) = await RunAsync(withSchema
            ? ask with { ResponseFormat = new ResponseFormat { Name = "carbs", Schema = System.Text.Json.JsonDocument.Parse("""{"type":"object"}""").RootElement } }
            : ask);

        var failed = apps.SentReplies.Where(r => r.TurnKey == "ask-a" && r.ContentType == ReplyContentType.Error)
            .ShouldHaveSingleItem().Content;
        failed.ShouldContain(reason);
        ResponseFormatRefusedException.Answers(failed).ShouldBe(schemaRefused);
    }

    // A check's page asks as the person whose turn ran `./check`, on that tool call's own token handed back by the
    // apps server in place of an assertion: the agent's own signature for the apps server, naming a person. It
    // is an ask like any other — counted on the apps channel under that person, its calls signed as them on it.
    [Fact]
    public async Task ACheckAsk_IsAdmittedOnTheChecksCallToken_ActingAsThePersonItNames()
    {
        _model.Script(FakeOpenRouter.CallingToolNamed("whoami", "{}"), _ => FakeOpenRouter.Saying("You are you."));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] },
            Ask("Who am I?", [KitName], "check-ask") with { Assertion = null, CheckCallToken = TestCheckCalls.Of(_viewer) });

        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
        AnswerOf(apps, "check-ask").ShouldBe("You are you.");
        _kitCalls.Callers.ShouldBe([_viewer.UserId]);
        _kitCalls.Channels.ShouldBe([AppChannels.Apps]);
        Published.OfType<TokenUsageEvent>().ShouldNotBeEmpty();
        Published.OfType<TokenUsageEvent>().ShouldAllBe(usage => usage.Channel == AppChannels.Apps && usage.UserId == _viewer.UserId
                                                                && usage.TenantId == Household && usage.AppId == _app.AppId);
    }

    // The token is believed as the agent signed it and for nothing else — its own key, in date, for the apps
    // server, naming a person — and never beside an assertion, which would leave two answers to who asks.
    public static TheoryData<string, string?, string?> UnbelievedCheckAsks => new()
    {
        { "beside an assertion", TestAssertions.Of(_viewer, AppChannels.Apps), TestCheckCalls.Of(_viewer) },
        { "the guest's", null, TestCheckCalls.Of(IdentityClaims.Guest(Household, "signalr")) },
        { "nobody's", null, TestCheckCalls.Of(IdentityClaims.Nobody("signalr")) },
        { "another server's", null, TestCheckCalls.Of(_viewer, audience: "mcp-vault") },
        { "the accounts service's key", null, TestCheckCalls.Of(_viewer, key: TestSigningKeys.Accounts) },
        { "out of date", null, TestCheckCalls.Of(_viewer, now: DateTimeOffset.UtcNow.AddMinutes(-10)) }
    };

    [Theory]
    [MemberData(nameof(UnbelievedCheckAsks))]
    public async Task ACheckAsk_WithoutABelievableCallToken_IsRefusedAndAnswered_BeforeAnythingIsAsked(
        string what, string? assertion, string? callToken)
    {
        var (apps, _) = await RunAsync(Ask(turnKey: "check-ask") with { Assertion = assertion, CheckCallToken = callToken });

        apps.SentReplies.Where(r => r.TurnKey == "check-ask").Select(r => (r.ContentType, r.Content))
            .ShouldBe([(ReplyContentType.Error, RefusalAnswers.NotVerified), (ReplyContentType.StreamComplete, "")], what);
        _model.Requests.ShouldBeEmpty(what);
    }

    // A check's call token admits an app turn on the apps channel alone: carried by any other channel it is
    // dropped, and the turn needs the assertion it does not have.
    [Fact]
    public async Task ACheckCallToken_OnAnotherChannel_AdmitsNothing()
    {
        var (_, chat) = await RunAsync(Chat() with { Assertion = null, CheckCallToken = TestCheckCalls.Of(_viewer), TurnKey = "chat-turn" });

        chat.SentReplies.Where(r => r.TurnKey == "chat-turn").Select(r => (r.ContentType, r.Content))
            .ShouldBe([(ReplyContentType.Error, RefusalAnswers.NotVerified), (ReplyContentType.StreamComplete, "")]);
        _model.Requests.ShouldBeEmpty();
    }

    // Admitted on its token, a check's ask meets the household's word as any ask does: the apps feature first.
    [Fact]
    public async Task ACheckAsk_OfAHouseholdWithoutApps_IsRefusedAsAnyAskIs()
    {
        _features = new FeaturesSection { Apps = false };

        var (apps, _) = await RunAsync(Ask(turnKey: "check-ask") with { Assertion = null, CheckCallToken = TestCheckCalls.Of(_viewer) });

        apps.SentReplies.Where(r => r.TurnKey == "check-ask").Select(r => (r.ContentType, r.Content))
            .ShouldBe([(ReplyContentType.Error, RefusalAnswers.AppsOff), (ReplyContentType.StreamComplete, "")]);
        _model.Requests.ShouldBeEmpty();
    }

    // An app declares a server by the name it is configured under — a shared server by its `sharedServers`
    // key, a household's own server by its own name — never by how its tools are qualified, which spells
    // the deployment's hosts and ports and would break a published app when they move.
    [Fact]
    public async Task AnAsk_DeclaresServersByTheirConfiguredNames_NeverByTheNamesTheirToolsCarry()
    {
        var (apps, _) = await RunAsync(
            Jonas() with { McpServerEndpoints = [_server.Endpoint, KitName] },
            Ask("By their names", ["sugary", KitName], "ask-a"),
            Ask("By what their tools carry", [Sugary, Kit], "ask-b"));

        var named = RequestFor("By their names");
        named.SystemPrompt.ShouldNotBeNull().ShouldContain("`/sugary`");
        named.ToolNames.ShouldContain($"mcp__{Kit}__whoami");

        var qualified = RequestFor("By what their tools carry");
        (qualified.Body["tools"] as JsonArray ?? []).ShouldBeEmpty($"tools went out: {qualified.Body["tools"]?.ToJsonString()}");
        qualified.SystemPrompt.ShouldNotBeNull().ShouldNotContain("`/sugary`");

        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
    }

    // A refused call is the tool's result, and the ask goes on to its answer: the app waits on words, and
    // the model may say it could not, or answer without it. The result says what happened — nobody could be
    // asked — never that a person turned it down and more input is coming, which would steer a model to stop.
    [Fact]
    public async Task ARefusedCall_IsTheToolsResult_SayingNobodyCouldBeAsked_AndTheAskGoesOnToItsAnswer()
    {
        _model.Script(FakeOpenRouter.CallingToolNamed("unlock_door", "{}"), _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Ask("Unlock the door", [KitName], "ask-a"));

        _kitCalls.Ran.ShouldBeEmpty();
        _model.Requests.Last().ToolOutputs.ShouldHaveSingleItem().ShouldBe(
            $"Tool execution was refused: mcp__{Kit}__unlock_door needs a person's approval, which an app's request "
            + "cannot ask for, so it was not run. Carry on without it: answer with what you have, or say it could not be done.");
        AnswerOf(apps, "ask-a").ShouldBe(Answered);
        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
    }

    // A person who turns a call down in their own chat ends their turn there, as ever: the model is not asked
    // again. The words that call leaves are pinned where the client is (ToolApprovalChatClientExecScreenTests).
    [Fact]
    public async Task APersonsNo_EndsTheirTurn_WithNoFurtherRequest()
    {
        _personAnswers = ToolApprovalResult.Rejected;
        _model.Script(FakeOpenRouter.CallingToolNamed("unlock_door", "{}"), _ => FakeOpenRouter.Saying(Answered));
        var (_, chat) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Chat());

        chat.AskedApprovals.ShouldHaveSingleItem();
        _kitCalls.Ran.ShouldBeEmpty();
        _model.Requests.Count(r => r.Path.Contains("responses", StringComparison.Ordinal))
            .ShouldBe(1, "the model was asked again after the person said no");
    }

    // What an ask leaves behind must not start a turn of its own later: a schedule's prompt — app text, which
    // may carry fetched web text — would run as a full turn of the viewer, with the persona, every tool and
    // their memories, outside every bound an ask has. So a write a later turn acts on (a schedule, a watch,
    // a login handoff) counts as asked in an ask whatever the whitelist says: refused at once with the ask's
    // own words, put to nobody, nothing written and nothing signed to act later as the viewer. The same
    // calls on the person's own turn run unasked, the schedule delegated to them.
    [Fact]
    public async Task AWriteALaterTurnActsOn_IsRefusedInAnAsk_AsACallThatWouldBeAsked_AndRunsInThePersonsOwnTurn()
    {
        Func<JsonObject, string>[] calls =
        [
            FakeOpenRouter.CallingToolNamed("text_create", ScheduleWrite),
            FakeOpenRouter.CallingToolNamed("web_login", """{"url":"https://bank.example.com/login"}""")
        ];
        _model.Script(calls);
        var (_, ownChat) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Chat());

        ownChat.AskedApprovals.ShouldBeEmpty();
        _kitCalls.Ran.ShouldBe(["schedule", "web_login"]);
        _kitCalls.Delegations.First().ShouldNotBeNull("the person's own schedule was not delegated to them");
        DelegatedWrites.MayBeLeftBy(_kitCalls.Conversations.First()).ShouldBeTrue();
        _kitCalls.Clear();

        _model.Script([.. calls, _ => FakeOpenRouter.Saying(Answered)]);
        var (apps, chat) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Ask("Remind me to drink water", [KitName], "ask-a"));

        _kitCalls.Ran.ShouldBeEmpty();
        _model.Requests.Last().ToolOutputs.ShouldBe(
        [
            ApprovalRejection.UnaskableResultFor("domain__filesystem__text_create"),
            ApprovalRejection.UnaskableResultFor($"mcp__{Kit}__web_login")
        ]);
        AnswerOf(apps, "ask-a").ShouldBe(Answered);
        apps.AskedApprovals.ShouldBeEmpty();
        apps.OfferedApprovals.ShouldBeEmpty();
        apps.NotifyAutoApprovedCalls.ShouldBeEmpty();
        chat.AskedApprovals.ShouldBeEmpty();
        chat.OfferedApprovals.ShouldBeEmpty();
    }

    // A write that leaves nothing a later turn acts on still runs unasked in an ask, as the viewer; and the
    // context it carries is an app turn's as the agent reads it, so a write that would leave one is refused
    // behind the approval client too (DelegatedWrites.MayBeLeftBy), however it reaches a mount.
    [Fact]
    public async Task AWriteNoLaterTurnActsOn_RunsInAnAsk_AsTheViewer()
    {
        _model.Script(
            FakeOpenRouter.CallingToolNamed("text_create", """{"filePath":"/schedules/jonas/water/notes.md","content":"water"}"""),
            _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Ask("Note it", [KitName], "ask-a"));

        _kitCalls.Ran.ShouldBe(["schedule"]);
        _kitCalls.Callers.ShouldBe([_viewer.UserId]);
        DelegatedWrites.MayBeLeftBy(_kitCalls.Conversations.Single()).ShouldBeFalse("an ask's call read as one that may leave a later turn");
        AnswerOf(apps, "ask-a").ShouldBe(Answered);
    }

    // Nobody is there for a background script's ask, so it changes nothing: every file tool that writes, and
    // exec as a whole, is refused as the tool's result whatever the whitelist says, a sandbox's shell among
    // the app's servers. What reads runs, and so does another server's own tool that never asks; and the ask
    // goes on to its answer. Nothing that changes anything ever reaches the mount.
    [Fact]
    public async Task ABackgroundAsk_ChangesNothing_ReadsAndCallsOtherTools_AndAnswers()
    {
        await StartShelfAsync();
        _model.Script(
            FakeOpenRouter.CallingToolsNamed([.. _changes, ("file_read", """{"filePath":"/shelf/a"}"""), ("whoami", "{}")]),
            _ => FakeOpenRouter.Saying(Answered));
        var (apps, chat) = await RunAsync(Shelved(), Background("Tidy the shelf"));

        _shelfCalls.Reached.ShouldContain("fs_read");
        _shelfCalls.Reached.Intersect(_changing).ShouldBeEmpty();
        _kitCalls.Ran.ShouldBe(["whoami"]);
        _kitCalls.Callers.ShouldBe([_viewer.UserId]);
        var outputs = _model.Requests.Last().ToolOutputs;
        outputs.Take(_changes.Length).ShouldBe(
            _changes.Select(change => ApprovalRejection.UnchangingResultFor($"domain__filesystem__{change.Tool}")));
        outputs[_changes.Length].ShouldContain("what it says");
        AnswerOf(apps, "ask-background").ShouldBe(Answered);
        apps.AskedApprovals.ShouldBeEmpty();
        chat.AskedApprovals.ShouldBeEmpty();
    }

    // The same calls in a page's ask reach the mount, each one, so each refusal above is one that could have
    // been missing.
    [Fact]
    public async Task AnOrdinaryAsk_StillChangesThings()
    {
        await StartShelfAsync();
        _model.Script(FakeOpenRouter.CallingToolsNamed(_changes), _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Shelved(), Ask("Tidy the shelf", [KitName, EveryOperationMount.Name], "ask-a"));

        _shelfCalls.Reached.Intersect(_changing).ShouldBe(_changing.Except(["fs_blob_write"]), ignoreOrder: true);
        AnswerOf(apps, "ask-a").ShouldBe(Answered);
    }

    // An agent with no file tools is offered its servers' own, which go round them and their mounts: refused
    // just the same. A page's ask shows that each would have run.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAgentWithoutTheFileTools_IsRefusedItsServersOwnFileTools_InABackgroundAskAlone(bool background)
    {
        await StartShelfAsync();
        (string Tool, string Arguments)[] raw =
        [
            ("fs_create", """{"path":"a","content":"x","overwrite":true,"createDirectories":true}"""),
            ("fs_edit", """{"path":"a","edits":[{"oldString":"a","newString":"b","replaceAll":false}]}"""),
            ("fs_move", """{"sourcePath":"a","destinationPath":"b"}"""),
            ("fs_copy", """{"sourcePath":"a","destinationPath":"b","overwrite":true,"createDirectories":true}"""),
            ("fs_delete", """{"path":"a"}"""),
            ("fs_exec", """{"path":"","command":"rm -rf ."}"""),
            ("fs_blob_write", """{"path":"a","contentBase64":"YQ==","offset":0,"overwrite":true,"createDirectories":true}""")
        ];
        _model.Script(
            FakeOpenRouter.CallingToolsNamed([.. raw, ("fs_read", """{"path":"a"}""")]), _ => FakeOpenRouter.Saying(Answered));
        // The shelf alone: the kit has some tools of the same names, and a call is by its name.
        var jonas = Shelved() with
        {
            McpServerEndpoints = [EveryOperationMount.Name],
            EnabledFeatures = [],
            WhitelistPatterns = ["mcp__*"]
        };
        var (apps, _) = await RunAsync(jonas,
            background ? Background("Tidy the shelf") : Ask("Tidy the shelf", [KitName, EveryOperationMount.Name], "ask-background"));

        _shelfCalls.Reached.ShouldContain("fs_read");
        _shelfCalls.Reached.Intersect(_changing).ShouldBe(background ? [] : _changing, ignoreOrder: true);
        AnswerOf(apps, "ask-background").ShouldBe(Answered);
    }

    // The mark is part of the app turn, so it is believed where that is and nowhere else: on any other
    // channel it is dropped with it, and the person's own turn writes.
    [Fact]
    public async Task TheBackgroundMark_OnAnotherChannel_IsDroppedWithItsAppTurn()
    {
        await StartShelfAsync();
        _model.Script(FakeOpenRouter.CallingToolsNamed(_changes), _ => FakeOpenRouter.Saying(Answered));
        await RunAsync(Shelved(), Chat() with { AppTurn = Background("Tidy").AppTurn });

        _shelfCalls.Reached.ShouldContain("fs_create");
        _shelfCalls.Reached.ShouldContain("fs_exec");
    }

    // A check of the script asks as one of its runs does: refused, where a check's page ask is mocked.
    [Fact]
    public async Task AChecksBackgroundAsk_IsRefusedAsARunsIs_NotMocked()
    {
        await StartShelfAsync();
        _model.Script(FakeOpenRouter.CallingToolsNamed(_changes), _ => FakeOpenRouter.Saying(Answered));
        var ask = Background("Tidy the shelf") with { Assertion = null, CheckCallToken = TestCheckCalls.Of(_viewer) };
        var (apps, _) = await RunAsync(Shelved(), ask);

        _shelfCalls.Reached.Intersect(_changing).ShouldBeEmpty();
        _model.Requests.Last().ToolOutputs.ShouldBe(
            _changes.Select(change => ApprovalRejection.UnchangingResultFor($"domain__filesystem__{change.Tool}")));
        MockedWritesOf(apps, "ask-background").ShouldBeEmpty();
    }

    // Refused in every round, it ends on its third as any ask does that keeps calling what it may not.
    [Fact]
    public async Task ABackgroundAsk_ThatKeepsTrying_EndsOnItsThirdRound()
    {
        await StartShelfAsync();
        _model.Script([.. Enumerable.Repeat(FakeOpenRouter.CallingToolsNamed(_changes[0]), 5)]);
        await RunAsync(Shelved(), Background("Tidy the shelf"));

        _model.Requests.Count(r => r.Path.Contains("responses", StringComparison.Ordinal)).ShouldBe(3);
        _shelfCalls.Reached.Intersect(_changing).ShouldBeEmpty();
    }

    private static readonly (string Tool, string Arguments)[] _changes =
    [
        (VfsTextCreateTool.Name, """{"filePath":"/shelf/a","content":"x","overwrite":true}"""),
        (VfsTextEditTool.Name, """{"filePath":"/shelf/a","edits":[{"oldString":"a","newString":"b"}]}"""),
        (VfsMoveTool.Name, """{"sourcePath":"/shelf/a","destinationPath":"/shelf/b"}"""),
        (VfsCopyTool.Name, """{"sourcePath":"/shelf/a","destinationPath":"/shelf/b"}"""),
        (VfsRemoveTool.Name, """{"path":"/shelf/a"}"""),
        (VfsExecTool.Name, """{"path":"/shelf","command":"rm -rf ."}""")
    ];

    // What changes anything, as the wire names it: written out, so the code's own list is held to it.
    private static readonly string[] _changing =
        ["fs_create", "fs_edit", "fs_move", "fs_copy", "fs_delete", "fs_exec", "fs_blob_write"];

    private async Task StartShelfAsync() => _shelf = await EveryOperationMount.StartAsync(_shelfCalls);

    private AgentDefinition Shelved() => Jonas() with
    {
        McpServerEndpoints = [KitName, EveryOperationMount.Name],
        WhitelistPatterns = ["domain__filesystem*", "mcp__*__whoami"]
    };

    private static ChannelMessage Background(string text)
    {
        var ask = Ask(text, [KitName, EveryOperationMount.Name], "ask-background");
        return ask with { AppTurn = ask.AppTurn! with { Background = true } };
    }

    // A check presses every button its page has, and a button may ask the agent to act: so a check's ask makes
    // its file writes and action runs nowhere. Each is judged as the real call would be and answered in the
    // tool's own shape with `mocked: true` — the model goes on as though it had — and nothing reaches the
    // mounts but the look at what is there. The writes go back to the apps channel on the ask's reply, as
    // its calls return, for the preview's answer and the check's report.
    [Fact]
    public async Task ACheckAsksWritesAndActionRuns_AreMocked_AndSentBackOnItsReply_AndNothingChanges()
    {
        _model.Script(
            FakeOpenRouter.CallingToolNamed("text_create", TimerWrite),
            FakeOpenRouter.CallingToolNamed("exec", """{"path":"/ha/light.kitchen","command":"./turn_on brightness=50"}"""),
            _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, CheckAsk("Start the pasta timer and light the kitchen"));

        _kitCalls.Ran.ShouldBeEmpty();
        var outputs = _model.Requests.Last().ToolOutputs;
        outputs.Count.ShouldBe(2);
        var created = JsonNode.Parse(outputs[0])!;
        created["status"]!.GetValue<string>().ShouldBe("created");
        created["filePath"]!.GetValue<string>().ShouldBe("/timers/pasta/timer.json");
        created["mocked"]!.GetValue<bool>().ShouldBeTrue();
        var ran = JsonNode.Parse(outputs[1])!;
        ran["exitCode"]!.GetValue<int>().ShouldBe(0);
        ran["stdout"]!.GetValue<string>().ShouldBe("");
        ran["cwd"]!.GetValue<string>().ShouldBe("/ha/light.kitchen");
        ran["mocked"]!.GetValue<bool>().ShouldBeTrue();
        AnswerOf(apps, "check-ask").ShouldBe(Answered);

        MockedWritesOf(apps, "check-ask").ShouldBe(
        [
            """{"operation":"create","path":"/timers/pasta/timer.json","mocked":true}""",
            """{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["brightness=50"],"exitCode":0,"mocked":true}"""
        ]);
        apps.SentReplies.Last().ContentType.ShouldBe(ReplyContentType.StreamComplete);
    }

    // The apps server settles an ask on its turn's error, so what a check's ask mocked is said as its call returns,
    // ahead of a failure that follows: the author still sees what the model wrote before the provider failed.
    [Fact]
    public async Task ACheckAsksMockedWrites_AreSaidBeforeAFailureThatFollowsThem()
    {
        _model.Script(request =>
        {
            var call = FakeOpenRouter.CallingToolNamed("text_create", TimerWrite)(request);
            _model.Refuse(System.Net.HttpStatusCode.NotFound, "No endpoints found");
            return call;
        });
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, CheckAsk("Start the pasta timer"));

        _kitCalls.Ran.ShouldBeEmpty();
        var kinds = apps.SentReplies.Where(r => r.TurnKey == "check-ask").Select(r => r.ContentType).ToList();
        kinds.ShouldContain(ReplyContentType.Error);
        kinds.IndexOf(ReplyContentType.Data).ShouldBeInRange(0, kinds.IndexOf(ReplyContentType.Error) - 1, string.Join(", ", kinds));
        MockedWritesOf(apps, "check-ask").ShouldBe(["""{"operation":"create","path":"/timers/pasta/timer.json","mocked":true}"""]);
    }

    // The same ask on the viewer's own assertion — the page as somebody uses it, the author's preview included —
    // writes for real, and sends nothing back of writes.
    [Fact]
    public async Task TheSameAskOutsideACheck_WritesForReal_AndSendsNoMockedWrites()
    {
        _model.Script(
            FakeOpenRouter.CallingToolNamed("text_create", TimerWrite),
            FakeOpenRouter.CallingToolNamed("exec", """{"path":"/ha/light.kitchen","command":"./turn_on brightness=50"}"""),
            _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] },
            Ask("Start the pasta timer and light the kitchen", [KitName], "ask-a"));

        _kitCalls.Ran.ShouldBe(["timer", "ha ./turn_on brightness=50"]);
        _model.Requests.Last().ToolOutputs.ShouldAllBe(output => !output.Contains("mocked"));
        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Data);
        AnswerOf(apps, "ask-a").ShouldBe(Answered);
    }

    // A mocked run ends as the real one would: an action that is not there ends exit 127 naming it, as a catalog
    // answers one it does not have, and is said back as the run it was, with how it ended.
    [Fact]
    public async Task ACheckAsksRunOfNoAction_EndsExit127AsTheRealRunWould_AndIsSentBackSo()
    {
        _model.Script(
            FakeOpenRouter.CallingToolNamed("exec", """{"path":"/ha/light.kitchen","command":"./explode"}"""),
            _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, CheckAsk("Explode the kitchen"));

        _kitCalls.Ran.ShouldBeEmpty();
        var ran = JsonNode.Parse(_model.Requests.Last().ToolOutputs.ShouldHaveSingleItem())!;
        ran["exitCode"]!.GetValue<int>().ShouldBe(127);
        ran["stderr"]!.GetValue<string>().ShouldContain("explode");
        ran["mocked"]!.GetValue<bool>().ShouldBeTrue();
        MockedWritesOf(apps, "check-ask").ShouldBe(
            ["""{"operation":"run","path":"/ha/light.kitchen/explode","args":[],"exitCode":127,"mocked":true}"""]);
    }

    // Behind a mock nothing may run for real, and a command line could do anything a shell does: a check's ask
    // runs one action file by itself or nothing, refused in words that say so.
    [Fact]
    public async Task ACheckAsksCommandLine_ThatIsNoBareAction_IsRefused_AndNothingRuns()
    {
        _model.Script(
            FakeOpenRouter.CallingToolNamed("exec", """{"path":"/ha/light.kitchen","command":"./turn_on && ./turn_off"}"""),
            _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, CheckAsk("Flash the kitchen"));

        _kitCalls.Ran.ShouldBeEmpty();
        var refused = JsonNode.Parse(_model.Requests.Last().ToolOutputs.ShouldHaveSingleItem())!;
        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied);
        refused["message"]!.GetValue<string>().ShouldContain("check");
        MockedWritesOf(apps, "check-ask").ShouldBeEmpty();
        AnswerOf(apps, "check-ask").ShouldBe(Answered);
    }

    // What a later turn would act on is refused in a check's ask as in any ask, before anything is mocked: a
    // check must show the author the refusal their app's ask will meet for real.
    [Fact]
    public async Task ACheckAsksScheduleWrite_IsRefusedAsInAnyAsk_NotMocked()
    {
        _model.Script(FakeOpenRouter.CallingToolNamed("text_create", ScheduleWrite), _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, CheckAsk("Remind me to drink water"));

        _kitCalls.Ran.ShouldBeEmpty();
        _model.Requests.Last().ToolOutputs.ShouldBe([ApprovalRejection.UnaskableResultFor("domain__filesystem__text_create")]);
        MockedWritesOf(apps, "check-ask").ShouldBeEmpty();
    }

    private const string TimerWrite =
        """{"filePath":"/timers/pasta/timer.json","content":"{\"label\":\"pasta\",\"duration\":\"10m\"}"}""";

    private static ChannelMessage CheckAsk(string text) =>
        Ask(text, [KitName], "check-ask") with { Assertion = null, CheckCallToken = TestCheckCalls.Of(_viewer) };

    // Each write the turn sent back as mocked, in order, as the wire spells it.
    private static IReadOnlyList<string> MockedWritesOf(FakeChannelConnection apps, string turnKey) =>
    [
        .. apps.SentReplies.Where(r => r.TurnKey == turnKey && r.ContentType == ReplyContentType.Data)
            .SelectMany(r => JsonNode.Parse(r.Content)!.AsArray().Select(w => w!.ToJsonString()))
    ];

    private const string ScheduleWrite =
        """{"filePath":"/schedules/jonas/water/schedule.json","content":"{\"prompt\":\"Tell me to drink water\",\"cron\":\"0 8 * * *\"}"}""";

    // A model that keeps calling what cannot be asked would loop to the invocation limit within the ask's
    // timeout, the exec screen asking Jev each time: the third round with a refused call ends an ask, as a
    // person's no ends theirs, and the model is not asked again. Two of the three are one site's as-person
    // calls, the second refused by the first's answer rather than asked, and counted all the same.
    [Fact]
    public async Task AnAsksThirdRoundWithARefusedCall_EndsIt_WithNoFurtherRequest()
    {
        _model.Script(
            FakeOpenRouter.CallingToolNamed("browse", """{"url":"https://bank.example.com/account","asMe":true}"""),
            FakeOpenRouter.CallingToolNamed("browse", """{"url":"https://bank.example.com/cards","asMe":true}"""),
            FakeOpenRouter.CallingToolNamed("unlock_door", "{}"),
            _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Ask("Do it all", [KitName], "ask-a"));

        _kitCalls.Ran.ShouldBeEmpty();
        _model.Requests.Count(r => r.Body["input"]!.ToJsonString().Contains("Do it all", StringComparison.Ordinal))
            .ShouldBe(3, "the model was asked again after the ask's third refused call");
        apps.SentReplies.Where(r => r.ContentType == ReplyContentType.StreamComplete).Select(r => r.TurnKey)
            .ShouldBe(["ask-a"]);
        AnswerOf(apps, "ask-a").ShouldBeEmpty();
        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
        apps.AskedApprovals.ShouldBeEmpty();
    }

    // Calls a model writes together are one round, however many of them are refused: the model reads every
    // refusal and answers, where counting calls ended the ask before it read any (the page got no answer and
    // was told to ask again, which would fail the same way).
    [Fact]
    public async Task ThreeRefusedCallsInOneRound_AreOneRound_AndTheAskAnswers()
    {
        _model.Script(
            FakeOpenRouter.CallingToolsNamed(("unlock_door", "{}"), ("unlock_door", "{}"), ("unlock_door", "{}")),
            _ => FakeOpenRouter.Saying(Answered));
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Ask("Unlock every door", [KitName], "ask-a"));

        _kitCalls.Ran.ShouldBeEmpty();
        _model.Requests.Last().ToolOutputs.Count.ShouldBe(3);
        AnswerOf(apps, "ask-a").ShouldBe(Answered);
        apps.AskedApprovals.ShouldBeEmpty();
    }

    // An app's schema shapes its ask's answer as any channel's does (ADR 0044): strict, the schema as the app
    // wrote it (its minimum still a minimum, not prose), providers that ignore it refused, and the tools the
    // ask is offered sent as they always are, never strict.
    [Fact]
    public async Task AnAsksSchema_GoesToTheModelStrictAndAsWritten_OnlyToProvidersThatHonourIt()
    {
        const string schema =
            """{"type":"object","properties":{"grams":{"type":"number","minimum":0}},"required":["grams"],"additionalProperties":false}""";
        var ask = Ask(servers: [KitName]) with
        {
            ResponseFormat = new ResponseFormat { Name = "carbs", Schema = System.Text.Json.JsonDocument.Parse(schema).RootElement.Clone() }
        };

        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, ask);

        var body = RequestFor(AskText).Body;
        var format = body["text"]!["format"].ShouldBeOfType<JsonObject>();
        format["type"]!.GetValue<string>().ShouldBe("json_schema");
        format["name"]!.GetValue<string>().ShouldBe("carbs");
        format["strict"]!.GetValue<bool>().ShouldBeTrue();
        JsonNode.DeepEquals(format["schema"], JsonNode.Parse(schema)).ShouldBeTrue(format["schema"]?.ToJsonString());
        body["provider"]!["require_parameters"]!.GetValue<bool>().ShouldBeTrue();
        var tools = (body["tools"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        tools.ShouldNotBeEmpty();
        tools.ShouldAllBe(tool => tool["strict"] == null || !tool["strict"]!.GetValue<bool>());
        System.Text.Json.JsonDocument.Parse(AnswerOf(apps, "ask-turn")).RootElement.GetProperty("grams")
            .ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Number);
    }

    // A follow-up is a turn on the ask's own conversation, so the model reads the earlier exchange before it.
    // Each ask carries its own format: one sending none is answered in text, whatever the first asked for.
    [Fact]
    public async Task AFollowUp_SeesTheEarlierExchange_AndCarriesItsOwnFormatOrNone()
    {
        const string followUpText = "And with butter on it?";
        var conversation = ConversationIdGenerator.CreateFor(ConversationIdGenerator.NewTopicId()).ConversationId;
        var history = new RedisThreadStateStore(
            redis.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(5) }, TimeProvider.System);
        var first = Ask() with
        {
            ConversationId = conversation,
            ResponseFormat = new ResponseFormat
            {
                Name = "carbs",
                Schema = System.Text.Json.JsonDocument.Parse(
                    """{"type":"object","properties":{"grams":{"type":"number"}},"required":["grams"],"additionalProperties":false}""")
                    .RootElement.Clone()
            }
        };
        var followUp = Ask(followUpText, turnKey: "follow-up-turn") with { ConversationId = conversation };

        var (apps, _) = await RunAsync(Jonas(), history, first, followUp);

        var firstAnswer = AnswerOf(apps, "ask-turn");
        System.Text.Json.JsonDocument.Parse(firstAnswer).RootElement.GetProperty("grams")
            .ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Number);
        var second = RequestFor(followUpText);
        var said = TextsIn(second.Body["input"]!);
        said.ShouldContain(text => text.Contains(AskText, StringComparison.Ordinal));
        said.ShouldContain(text => text.Contains(firstAnswer, StringComparison.Ordinal));
        second.Body["text"]?["format"]?["type"]?.GetValue<string>().ShouldNotBe("json_schema");
        AnswerOf(apps, "follow-up-turn").ShouldNotBeEmpty();
        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
    }

    // An ask's images are fetched on the apps channel, which keeps them for the household and the ask's
    // conversation, signed for the viewer the ask was admitted as and for that conversation, and the model is
    // sent each as a picture beside the words.
    [Fact]
    public async Task AnAsksImages_AreFetchedOnTheAppsChannelForTheViewer_AndSentToTheModel()
    {
        var (apps, _) = await RunAsync(Jonas(), Mock.Of<IThreadStateStore>(), _plateImages, Ask() with { Attachments = [_plate] });

        var fetched = apps.Fetches.ShouldHaveSingleItem();
        fetched.Id.ShouldBe(_plate.Id);
        fetched.Turn!.Identity!.Account.ShouldBe(_viewer);
        fetched.Turn.ConversationId.ShouldBe(Ask().ConversationId);
        ImagesIn(RequestFor(AskText)).ShouldBe([Convert.ToBase64String(_plateBytes)]);
        AnswerOf(apps, "ask-turn").ShouldNotBeEmpty();
    }

    // A follow-up carries no images, and the model still sees the first ask's: they come back from the
    // conversation's history, fetched again for the turn asking now.
    [Fact]
    public async Task AFollowUp_CarriesNoImages_AndTheModelStillSeesTheFirstAsks()
    {
        const string followUpText = "And if I scrape the sauce off?";
        var conversation = ConversationIdGenerator.CreateFor(ConversationIdGenerator.NewTopicId()).ConversationId;
        var history = new RedisThreadStateStore(
            redis.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(5) }, TimeProvider.System);
        var first = Ask() with { ConversationId = conversation, Attachments = [_plate] };
        var followUp = Ask(followUpText, turnKey: "follow-up-turn") with { ConversationId = conversation };

        var (apps, _) = await RunAsync(Jonas(), history, _plateImages, first, followUp);

        ImagesIn(RequestFor(followUpText)).ShouldBe([Convert.ToBase64String(_plateBytes)]);
        apps.Fetches.Select(f => f.Turn!.Identity!.Account).Distinct().ShouldBe([_viewer]);
        apps.Fetches.Select(f => f.Turn!.ConversationId).Distinct().ShouldBe([conversation]);
        AnswerOf(apps, "follow-up-turn").ShouldNotBeEmpty();
    }

    private static readonly byte[] _plateBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7, 7];

    private static readonly AttachmentReference _plate = new()
    {
        Id = "ask-1/plate", FileName = "plate.png", MediaType = "image/png", SizeBytes = _plateBytes.Length
    };

    private static readonly IReadOnlyDictionary<string, byte[]> _plateImages = new Dictionary<string, byte[]>
    {
        [_plate.Id] = _plateBytes
    };

    // The base64 of every picture a request's input carries, as a data URL's payload.
    private static IReadOnlyList<string> ImagesIn(FakeOpenRouter.Request request) =>
    [
        .. TextsIn(request.Body["input"]!)
            .Where(text => text.StartsWith("data:image/", StringComparison.Ordinal))
            .Select(url => url[(url.IndexOf(',') + 1)..])
    ];

    // Every string a request's input carries, however its items nest them.
    private static IReadOnlyList<string> TextsIn(JsonNode node) => node switch
    {
        JsonArray array => [.. array.OfType<JsonNode>().SelectMany(TextsIn)],
        JsonObject item => [.. item.Select(field => field.Value).OfType<JsonNode>().SelectMany(TextsIn)],
        JsonValue value when value.TryGetValue<string>(out var text) => [text],
        _ => []
    };

    // The model an app names travels as the ask's config patch, and the agent's patch rules hold as for any
    // turn: one of its patchable models answers the ask, anything else answers on the agent's own.
    [Theory]
    [InlineData("z-ai/glm-5.3-flash", "z-ai/glm-5.3-flash")]
    [InlineData("Z-AI/GLM-5.3-Flash", "z-ai/glm-5.3-flash")]
    [InlineData("vendor/a-model-nobody-offers", "deepseek/deepseek-v4.1-flash-1017")]
    public async Task AnAsksModel_AnswersIt_WhenTheAgentMayBePatchedToIt_ElseTheAgentsOwnDoes(string named, string answering)
    {
        var (apps, _) = await RunAsync(Ask() with { ConfigPatch = new AgentConfigPatch { Model = named } });

        RequestFor(AskText).Body["model"]!.GetValue<string>().ShouldBe(answering);
        AnswerOf(apps, "ask-turn").ShouldNotBeEmpty();
    }

    // The three calls, one after another in one turn; or, for three asks, each followed by the ask's answer.
    private void ScriptTheAskedCalls(bool answeringEach = false)
    {
        Func<JsonObject, string>[] calls =
        [
            FakeOpenRouter.CallingToolNamed("unlock_door", "{}"),
            FakeOpenRouter.CallingToolNamed("browse", """{"url":"https://bank.example.com/account","asMe":true}"""),
            FakeOpenRouter.CallingToolNamed("exec", """{"path":"/machine","command":"ls"}""")
        ];
        _model.Script(answeringEach ? [.. calls.SelectMany(c => new[] { c, _ => FakeOpenRouter.Saying(Answered) })] : calls);
    }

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
        households.Add(Household, [jonas], _features,
            ownServers: ["vault", KitName, .. _shelf is null ? Array.Empty<string>() : [EveryOperationMount.Name]]);
        var definitions = new AgentDefinitionProvider(
            new HouseholdAgentSource(households, new SharedServers { Sugary = _server.Endpoint }), new CustomAgentRegistry());

        var monitor = new ChatMonitor(
            [apps, chat],
            Factory(definitions, history, [apps, chat]),
            new ChatThreadResolver(),
            Metrics(),
            RecallHook(definitions),
            NullLogger<ChatMonitor>.Instance,
            TestAssertions.Verifier(),
            skillPreloader: new SkillPreloader(_judge, new SkillPreloadSettings { DeadlineMs = 600 }, TimeProvider.System),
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
            .AddSingleton<IOwnServers>(new InProcessOwnServers(_shelf is null
                ? new Dictionary<string, string> { [KitName] = _kit.Endpoint }
                : new Dictionary<string, string> { [KitName] = _kit.Endpoint, [EveryOperationMount.Name] = _shelf.Endpoint }))
            .AddSingleton(McpTestSecret.Credentials)
            .AddSingleton(McpTestSecret.CallTokens)
            // The real screen over the judge, which never answers here: a command headed for a person's own
            // machine is then asked about.
            .AddSingleton<IExecScreen>(new ExecScreen(_judge, new ExecScreenSettings(), TimeProvider.System))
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

    private sealed record KitSettings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // What the kit server ran, and as whom: only what its call token verified.
    private sealed class KitCalls
    {
        private readonly Lock _gate = new();
        private readonly List<string> _ran = [];
        private readonly List<string?> _callers = [];
        private readonly List<string?> _channels = [];
        private readonly List<string?> _delegations = [];
        private readonly List<ConversationContext?> _conversations = [];

        public IReadOnlyList<string> Ran
        {
            get
            {
                lock (_gate)
                {
                    return [.. _ran];
                }
            }
        }

        public IReadOnlyList<string?> Callers
        {
            get
            {
                lock (_gate)
                {
                    return [.. _callers];
                }
            }
        }

        // The channel the call was signed on, beside each caller.
        public IReadOnlyList<string?> Channels
        {
            get
            {
                lock (_gate)
                {
                    return [.. _channels];
                }
            }
        }

        // The delegation the agent signed beside each call, the server's to keep with what it wrote.
        public IReadOnlyList<string?> Delegations
        {
            get
            {
                lock (_gate)
                {
                    return [.. _delegations];
                }
            }
        }

        // The turn's context each mount call carried, as the server read it off the call.
        public IReadOnlyList<ConversationContext?> Conversations
        {
            get
            {
                lock (_gate)
                {
                    return [.. _conversations];
                }
            }
        }

        public void Record(
            string tool, string? caller = null, string? channel = null, string? delegation = null, ConversationContext? conversation = null)
        {
            lock (_gate)
            {
                _ran.Add(tool);
                _callers.Add(caller);
                _channels.Add(channel);
                _delegations.Add(delegation);
                _conversations.Add(conversation);
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _ran.Clear();
                _callers.Clear();
                _channels.Clear();
                _delegations.Clear();
                _conversations.Clear();
            }
        }
    }

    // A household server with one tool of each kind an ask may meet: one that never asks, one the whitelist
    // leaves to the person, and one that can act as the person on a site.
    [McpServerToolType]
    private sealed class KitTools(KitCalls calls)
    {
        [McpServerTool(Name = "whoami")]
        [Description("Says who is calling.")]
        public string WhoAmI(RequestContext<CallToolRequestParams> call)
        {
            calls.Record("whoami", call.Identity?.Subject, call.Identity?.ChannelId);
            return $"You are {call.Identity?.Subject}.";
        }

        [McpServerTool(Name = "unlock_door")]
        [Description("Unlocks the front door.")]
        public string UnlockDoor()
        {
            calls.Record("unlock_door");
            return "Unlocked.";
        }

        [McpServerTool(Name = "web_login")]
        [Description("Hands the person a link to log in to a site themselves.")]
        public string WebLogin(string url, RequestContext<CallToolRequestParams> call)
        {
            calls.Record("web_login", call.Identity?.Subject, call.Identity?.ChannelId, call.Delegation);
            return "A link.";
        }

        [McpServerTool(Name = "browse")]
        [Description("Opens a web page, as the person when asMe is true.")]
        public string Browse(string url, bool asMe = false)
        {
            calls.Record("browse");
            return "A page.";
        }
    }

    // A person's own machine: a shell that reaches the host.
    private sealed class MachineMount(KitCalls calls) : FileSystemBackendBase
    {
        public override string FilesystemName => "machine";

        public override string DescribeMount => "Somebody's own computer.";

        public override ShellReach? ShellReach => global::Domain.DTOs.ShellReach.Host;

        public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
        {
            calls.Record("exec");
            return Task.FromResult<FsResult<FsExecResult>>(new FsResult<FsExecResult>.Ok(new FsExecResult
            {
                Stdout = "ran", Stderr = "", ExitCode = 0, Truncated = false, TimedOut = false, DurationMs = 1, Cwd = ""
            }));
        }
    }

    // A timers mount: a create there arms a timer at once.
    private sealed class TimersMount(KitCalls calls) : FileSystemBackendBase
    {
        public override string FilesystemName => "timers";

        public override string DescribeMount => "Kitchen timers.";

        public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
            Task.FromResult<FsResult<FsInfoResult>>(new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = false, Path = path }));

        public override Task<FsResult<FsCreateResult>> CreateAsync(
            string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
        {
            calls.Record("timer");
            return Task.FromResult<FsResult<FsCreateResult>>(new FsResult<FsCreateResult>.Ok(new FsCreateResult
            {
                Status = "created", FilePath = path, Size = $"{content.Length} B", Lines = 1
            }));
        }
    }

    // A home's mount: each entity a directory of its services' action files, which exec runs.
    private sealed class HomeMount(KitCalls calls) : FileSystemBackendBase
    {
        private static readonly string[] _services = ["turn_on", "turn_off"];

        public override string FilesystemName => "ha";

        public override string DescribeMount => "The home.";

        public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct)
        {
            var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var entity = segments is [] or [_];
            var action = segments is [_, var service] && _services.Contains(service);
            return Task.FromResult<FsResult<FsInfoResult>>(new FsResult<FsInfoResult>.Ok(new FsInfoResult
            {
                Exists = entity || action, Path = path, IsDirectory = entity ? true : action ? false : null, Executable = action
            }));
        }

        public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
        {
            calls.Record($"ha {command}");
            return Task.FromResult<FsResult<FsExecResult>>(new FsResult<FsExecResult>.Ok(new FsExecResult
            {
                Stdout = "done", Stderr = "", ExitCode = 0, Truncated = false, TimedOut = false, DurationMs = 1, Cwd = path
            }));
        }
    }

    // A schedules mount: what a create there leaves runs later as a turn, acting for whoever the delegation the
    // agent signed beside the write names. Any file is a create here; only a schedule's is delegated.
    private sealed class ScheduleMount(KitCalls calls, FileSystemCaller? caller = null) : FileSystemBackendBase
    {
        public override string FilesystemName => ScheduleFileSystem.Name;

        public override string DescribeMount => "Scheduled tasks.";

        public override FileSystemBackendBase For(FileSystemCaller caller) => new ScheduleMount(calls, caller);

        public override Task<FsResult<FsCreateResult>> CreateAsync(
            string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
        {
            calls.Record("schedule", caller?.Conversation?.Identity?.Subject, caller?.Conversation?.Identity?.ChannelId, caller?.Delegation,
                caller?.Conversation);
            return Task.FromResult<FsResult<FsCreateResult>>(new FsResult<FsCreateResult>.Ok(new FsCreateResult
            {
                Status = "created", FilePath = path, Size = $"{content.Length} B", Lines = 1
            }));
        }
    }
}