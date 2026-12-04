using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Domain.Monitor;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Tools;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain;

namespace Tests.Integration.Agents;

public sealed partial class AppTurnAgentTests
{
    // The person whose turn ran `./check`, on that call's own token handed back by the apps server in place of an
    // assertion; otherwise an ask like any other.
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

    // Believed only as the agent signed it (its own key, in date, for the apps server, naming a person), and
    // never beside an assertion, which would leave two answers to who asks.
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

    // Dropped there, so the turn needs the assertion it does not have.
    [Fact]
    public async Task ACheckCallToken_OnAnotherChannel_AdmitsNothing()
    {
        var (_, chat) = await RunAsync(Chat() with { Assertion = null, CheckCallToken = TestCheckCalls.Of(_viewer), TurnKey = "chat-turn" });

        chat.SentReplies.Where(r => r.TurnKey == "chat-turn").Select(r => (r.ContentType, r.Content))
            .ShouldBe([(ReplyContentType.Error, RefusalAnswers.NotVerified), (ReplyContentType.StreamComplete, "")]);
        _model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACheckAsk_OfAHouseholdWithoutApps_IsRefusedAsAnyAskIs()
    {
        _features = new FeaturesSection { Apps = false };

        var (apps, _) = await RunAsync(Ask(turnKey: "check-ask") with { Assertion = null, CheckCallToken = TestCheckCalls.Of(_viewer) });

        apps.SentReplies.Where(r => r.TurnKey == "check-ask").Select(r => (r.ContentType, r.Content))
            .ShouldBe([(ReplyContentType.Error, RefusalAnswers.AppsOff), (ReplyContentType.StreamComplete, "")]);
        _model.Requests.ShouldBeEmpty();
    }

    // A check presses every button, and a button may ask the agent to act. Each write is judged as the real call
    // and answered in the tool's shape with `mocked: true`; only the look at what is there reaches the mounts.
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

    // The apps server settles an ask on its turn's error, so mocked writes are said as each call returns: the
    // author still sees what the model wrote before the provider failed.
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

    // On the viewer's own assertion: the page as somebody uses it, the author's preview included.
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

    // As a catalog answers an action it does not have.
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

    // A command line could do anything a shell does, so behind a mock only a bare action file runs.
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

    // A check must show the author the refusal their app's ask will meet for real.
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
}