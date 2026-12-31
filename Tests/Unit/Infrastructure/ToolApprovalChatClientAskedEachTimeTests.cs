using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Monitor;
using Domain.Tools;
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

    private AIFunction Tool() => AskedEachTime.Carried(
        AIFunctionFactory.Create((string to) =>
        {
            _ran.Add(to);
            return "ok";
        }, Send),
        new AskedEachTime(call => CallArguments.Text(call, "to") != "drafts"));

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