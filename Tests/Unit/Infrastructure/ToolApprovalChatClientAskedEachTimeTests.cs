using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Monitor;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.Domain.Monitor;
using Tests.Unit.Infrastructure.Helpers;
using static Tests.Unit.Infrastructure.Helpers.ToolApprovalResponseFactory;

namespace Tests.Unit.Infrastructure;

// A call its tool says is asked about each time (AskedEachTime): no standing yes lets it run, whoever gave it and
// however, and a turn nobody started by hand asks too. Shown with a stand-in tool that is asked about by its argument.
public class ToolApprovalChatClientAskedEachTimeTests
{
    private const string Send = "mcp__post__send";
    private const string Conversation = "7:42";

    private static readonly ConversationContext _turn = new(
        "jonas", Conversation, "fran", new ReplyTarget("signalr", Conversation),
        Principal: new Principal("signalr", "fran", new Account("home", "fran")));

    private readonly List<string> _ran = [];
    private readonly FakeChatClient _model = new();

    private readonly List<string?> _agreed = [];
    private AskedEachTime.Previewing? _preview;

    private AIFunction Tool() => AskedEachTime.Carried(
        AIFunctionFactory.Create((string to, AIFunctionArguments arguments) =>
        {
            _ran.Add(to);
            _agreed.Add(AskedEachTime.AgreedIn(arguments));
            return "ok";
        }, Send),
        new AskedEachTime(call => CallArguments.Text(call, "to") != "drafts", _preview));

    private static FsPreviewResult Shown(string agrees, bool asks = true) => new()
    {
        Path = "", Asks = asks, Agrees = agrees, Shows = new CallPreview("Send a message?", [new CallPreviewFact("To", "luis@example.com")])
    };

    private async Task<ChatResponse> CallAsync(
        ToolApprovalChatClient client, string to = "ana", ConversationContext? turn = null, bool asksNobody = false)
    {
        _model.SetNextResponse(CreateToolCallResponse(Send, $"call-{Guid.NewGuid():N}", new Dictionary<string, object?> { ["to"] = to }));
        var properties = new AdditionalPropertiesDictionary { ["ConversationContext"] = turn ?? _turn };
        if (asksNobody)
        {
            properties[ToolApprovalChatClient.AsksNobodyKey] = true;
        }

        return await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "go")], new ChatOptions { Tools = [Tool()], AdditionalProperties = properties });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WhitelistedOrWaived_ItIsStillAsked_AndSaysWhy(bool whitelisted, bool waived)
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Rejected) { Waived = waived };

        await CallAsync(new ToolApprovalChatClient(_model, handler, Conversation, whitelisted ? ["mcp__post__*"] : []));

        handler.RequestedApprovals.ShouldHaveSingleItem().ShouldHaveSingleItem().Screen.ShouldBe([ExecScreenCodes.EachTime]);
        _ran.ShouldBeEmpty();
    }

    // A yes that would answer for more than its call, from a page or a message drawn before a channel knew better, is a
    // yes to that call.
    [Theory]
    [InlineData(ToolApprovalResult.ApprovedAndRemember)]
    [InlineData(ToolApprovalResult.ApprovedForConversation)]
    [InlineData(ToolApprovalResult.Approved)]
    public async Task ApprovedOnce_TheNextIsAskedAgain_AndNothingIsRemembered(ToolApprovalResult answer)
    {
        var handler = new TestApprovalHandler(answer);
        var client = new ToolApprovalChatClient(_model, handler, Conversation);

        await CallAsync(client, "ana");
        await CallAsync(client, "luis");
        // The same tool on a call it does not ask about each time: undecided still, as nobody said yes to the tool.
        await CallAsync(client, "drafts");

        _ran.ShouldBe(["ana", "luis", "drafts"]);
        handler.RequestedApprovals.Count.ShouldBe(3);
    }

    // Remembered for its ordinary calls, the tool is still asked about for the rest.
    [Fact]
    public async Task ARememberedTool_IsStillAskedAboutForSuchACall()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.ApprovedAndRemember);
        var client = new ToolApprovalChatClient(_model, handler, Conversation);

        await CallAsync(client, "drafts");
        await CallAsync(client, "drafts");
        await CallAsync(client, "ana");

        handler.RequestedApprovals.Select(asked => asked.Single().Arguments["to"]).ShouldBe(["drafts", "ana"]);
    }

    [Fact]
    public async Task ACallTheToolDoesNotAskAbout_IsDecidedAsEver()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Rejected);

        await CallAsync(new ToolApprovalChatClient(_model, handler, Conversation, ["mcp__post__*"]), "drafts");

        handler.RequestedApprovals.ShouldBeEmpty();
        _ran.ShouldBe(["drafts"]);
    }

    [Fact]
    public async Task ATurnThatAsksNobody_IsRefused()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);

        await CallAsync(new ToolApprovalChatClient(_model, handler, Conversation, ["mcp__post__*"]), asksNobody: true);

        handler.RequestedApprovals.ShouldBeEmpty();
        _ran.ShouldBeEmpty();
    }

    // Nobody reads a worker's questions, and nobody can judge a whole message by ear. The turn goes on, to say what it
    // left ready.
    [Theory]
    [InlineData(true, "webchat", "worker cannot ask them")]
    [InlineData(false, ChannelIds.Voice, "cannot be done by ear")]
    public async Task AWorkerAndASpokenTurn_AreRefused_AndTold(bool isWorker, string channel, string told)
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);
        _preview = (_, _, _) => throw new InvalidOperationException("nothing is read for a question nobody is asked");

        var answer = await CallAsync(
            new ToolApprovalChatClient(_model, handler, Conversation, ["mcp__post__*"], isWorker: isWorker),
            turn: _turn with { Origin = new ReplyTarget(channel, Conversation) });

        handler.RequestedApprovals.ShouldBeEmpty();
        _ran.ShouldBeEmpty();
        ResultIn(answer).ShouldContain(told);
    }

    [Fact]
    public async Task WhatItWouldDo_IsShown_AndWhatWasShownGoesWithTheCall()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);
        ConversationContext? asked = null;
        _preview = (call, caller, _) =>
        {
            asked = caller;
            return Task.FromResult<FsResult<FsPreviewResult>>(new FsResult<FsPreviewResult>.Ok(Shown($"seal of {CallArguments.Text(call, "to")}")));
        };
        var client = new ToolApprovalChatClient(_model, handler, Conversation);

        await CallAsync(client, "ana");
        await CallAsync(client, "drafts");

        handler.RequestedApprovals.Select(requests => requests.Single().Shows?.Facts.Single().Value).ShouldBe(["luis@example.com", null]);
        _agreed.ShouldBe(["seal of ana", null]);
        asked.ShouldBe(_turn);
    }

    [Fact]
    public async Task ACallThatCannotBeMade_IsAnsweredWhy_AndNobodyIsAsked()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);
        _preview = (_, _, _) => Task.FromResult(FsError.NotFound<FsPreviewResult>("nobody of that name"));

        var answer = await CallAsync(new ToolApprovalChatClient(_model, handler, Conversation, ["mcp__post__*"]));

        handler.RequestedApprovals.ShouldBeEmpty();
        _ran.ShouldBeEmpty();
        ResultIn(answer).ShouldContain("nobody of that name");
    }

    // As `./send --help`: decided as any call of the tool's, and with nothing agreed to.
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task ACallWithNothingToAskAbout_IsDecidedAsEver(bool whitelisted, int asked)
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);
        _preview = (_, _, _) => Task.FromResult<FsResult<FsPreviewResult>>(new FsResult<FsPreviewResult>.Ok(Shown("seal", asks: false)));

        await CallAsync(new ToolApprovalChatClient(_model, handler, Conversation, whitelisted ? ["mcp__post__*"] : []));

        handler.RequestedApprovals.Count.ShouldBe(asked);
        handler.RequestedApprovals.SelectMany(requests => requests).ShouldAllBe(request => request.Screen == null && request.Shows == null);
        _agreed.ShouldBe([null]);
    }

    // Written and sent in one breath: what is shown is what the first call wrote.
    [Fact]
    public async Task WhatItWouldDo_IsReadOnceTheCallsBeforeItAreDone()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);
        var written = new TaskCompletionSource();
        var steps = new List<string>();
        var write = FootprintDeclaration.Declared(AIFunctionFactory.Create(async () =>
        {
            await written.Task;
            steps.Add("written");
        }, "mcp__post__write"), _ => CallFootprint.Everything);
        _preview = (_, _, _) =>
        {
            steps.Add("read");
            return Task.FromResult<FsResult<FsPreviewResult>>(new FsResult<FsPreviewResult>.Ok(Shown("seal")));
        };
        _model.SetNextResponse(new ChatResponse([new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("call-1", "mcp__post__write"),
            new FunctionCallContent("call-2", Send, new Dictionary<string, object?> { ["to"] = "ana" })
        ])])
        { FinishReason = ChatFinishReason.ToolCalls });

        var turn = new ToolApprovalChatClient(_model, handler, Conversation, ["mcp__post__write"]).GetResponseAsync(
            [new ChatMessage(ChatRole.User, "go")],
            new ChatOptions { Tools = [write, Tool()], AdditionalProperties = new() { ["ConversationContext"] = _turn } });
        await Task.Delay(50);
        written.SetResult();
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        steps.ShouldBe(["written", "read"]);
        _ran.ShouldBe(["ana"]);
    }

    private static string ResultIn(ChatResponse answer) => answer.Messages
        .SelectMany(message => message.Contents).OfType<FunctionResultContent>().ShouldHaveSingleItem().Result?.ToString() ?? "";

    // Nobody is present for a fire, and it asks all the same, where it delivers: turned down, or unanswered for as long
    // as the channel waits, it does not run.
    [Theory]
    [InlineData(MessageOriginKind.Schedule, ToolApprovalResult.Approved, true)]
    [InlineData(MessageOriginKind.Schedule, ToolApprovalResult.Rejected, false)]
    [InlineData(MessageOriginKind.Schedule, null, false)]
    [InlineData(MessageOriginKind.Watch, ToolApprovalResult.Rejected, false)]
    [InlineData(MessageOriginKind.Download, ToolApprovalResult.Rejected, false)]
    public async Task AFire_AsksOnTheChannelItDeliversTo(MessageOriginKind origin, ToolApprovalResult? answer, bool runs)
    {
        var clock = new ArmedClock();
        var schedules = new ApprovalChannel("scheduling");
        var telegram = new ApprovalChannel("telegram");
        var relay = new ApprovalRelay(schedules, [telegram], NullLogger.Instance, clock);
        var fire = _turn with { Origin = new ReplyTarget("telegram", "99"), OriginKind = origin };

        var turn = CallAsync(new ToolApprovalChatClient(_model, relay, Conversation, ["mcp__post__*"]), turn: fire);
        await Eventually.Until(() => telegram.Asked.Count == 1, "the delivery channel to be asked");
        telegram.Answer(answer);
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        schedules.Asked.ShouldBeEmpty();
        _ran.ShouldBe(runs ? ["ana"] : []);
    }
}