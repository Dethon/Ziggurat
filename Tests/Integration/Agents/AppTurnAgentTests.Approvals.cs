using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs;
using Domain.Security;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

public sealed partial class AppTurnAgentTests
{
    // Asked by the whitelist, by the exec screen (Jev's verdict missing on a person's own machine) or for acting
    // as the person on a site: never sent to the anchor nor offered elsewhere. On the person's own turn each is asked.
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

    // Nobody watches a conversation on the apps channel, so it is told of no auto-approval.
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

    // The app waits on words, so the ask goes on; the result never says a person turned it down and more input
    // is coming, which would steer a model to stop.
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

    // The words that call leaves are pinned in ToolApprovalChatClientExecScreenTests.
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

    // A page handed over wakes a later turn as a login does.
    [Fact]
    public async Task APageHandedOver_IsRefusedInAnAsk_AndDelegatedInThePersonsOwnTurn()
    {
        var call = FakeOpenRouter.CallingToolNamed("web_handoff", """{"url":"https://bank.example.com/pay","what":"Pay"}""");
        _model.Script([call]);
        await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Chat());

        _kitCalls.Ran.ShouldBe(["web_handoff"]);
        _kitCalls.Delegations.ShouldHaveSingleItem().ShouldNotBeNull();
        _kitCalls.Clear();

        _model.Script([call, _ => FakeOpenRouter.Saying(Answered)]);
        await RunAsync(Jonas() with { McpServerEndpoints = [KitName] }, Ask("Pay it", [KitName], "ask-a"));

        _kitCalls.Ran.ShouldBeEmpty();
        _model.Requests.Last().ToolOutputs.ShouldBe([ApprovalRejection.UnaskableResultFor($"mcp__{Kit}__web_handoff")]);
    }

    // apps.md, "An ask leaves nothing a later turn acts on": refused with the ask's own words, nothing written
    // and nothing signed to act later as the viewer. On the person's own turn they run unasked, delegated to them.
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
        _kitCalls.Delegations.ShouldAllBe(delegation => delegation != null, "what the person's own turn left was not delegated to them");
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

    // Its context reads as an app turn's, so a write that would leave one is refused behind the approval client
    // too (DelegatedWrites.MayBeLeftBy), however it reaches a mount.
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

    // Else a model would loop to the invocation limit within the ask's timeout, the exec screen asking Jev each
    // time. The two browse calls are one site's: the second is refused by the first's answer, and counts the same.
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

    // Counting calls rather than rounds ended the ask before the model read any refusal: the page got no
    // answer, and asking again would fail the same way.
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
}