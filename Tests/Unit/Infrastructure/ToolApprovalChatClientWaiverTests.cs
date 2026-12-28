using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools.FileSystem;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Unit.Infrastructure.Helpers;
using static Tests.Unit.Infrastructure.Helpers.ToolApprovalResponseFactory;

namespace Tests.Unit.Infrastructure;

// A person who waived the approvals of a conversation is asked about nothing the turn does there: not a
// tool nobody whitelisted, and not a command the exec screen would have flagged, which is not even judged.
// Browsing a site logged in as them is still asked about (user's decision, 2026-12-28).
public class ToolApprovalChatClientWaiverTests
{
    private const string Exec = "domain__filesystem__exec";
    private const string Browse = "mcp__websearch__web_browse";
    private const string Conversation = "7:42";

    private static readonly ConversationContext _turn = new(
        "jonas", Conversation, "fran", new ReplyTarget("signalr", Conversation),
        Principal: new Principal("signalr", "fran", new Account("home", "fran")));

    private readonly List<string> _ran = [];
    private readonly List<string> _judged = [];
    private readonly FakeChatClient _model = new();

    private AIFunction Tool(string name) => AIFunctionFactory.Create((string? url = null) => Ran(name), name);

    private AIFunction ExecTool() => ExecReach.Carried(
        AIFunctionFactory.Create((string command, string? path = null) => Ran(command), Exec),
        new ExecReach((_, _) => ShellReach.Host, () => "/laptop"));

    private string Ran(string what)
    {
        lock (_ran)
        {
            _ran.Add(what);
        }

        return "ok";
    }

    private ToolApprovalChatClient Client(TestApprovalHandler handler, params string[] whitelist) =>
        new(_model, handler, Conversation, whitelist, execScreen: new FlaggingScreen(_judged));

    private async Task CallAsync(
        ToolApprovalChatClient client, AIFunction tool, Dictionary<string, object?>? arguments = null,
        ConversationContext? turn = null, bool asksNobody = false)
    {
        _model.SetNextResponse(CreateToolCallResponse(tool.Name, $"call-{Guid.NewGuid():N}", arguments));
        var properties = new AdditionalPropertiesDictionary { ["ConversationContext"] = turn ?? _turn };
        if (asksNobody)
        {
            properties[ToolApprovalChatClient.AsksNobodyKey] = true;
        }

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "go")], new ChatOptions { Tools = [tool], AdditionalProperties = properties });
    }

    [Fact]
    public async Task AToolNobodyWhitelisted_RunsUnasked()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Rejected) { Waived = true };

        await CallAsync(Client(handler), Tool("mcp__shop__buy"));

        handler.RequestedApprovals.ShouldBeEmpty();
        _ran.ShouldBe(["mcp__shop__buy"]);
        handler.WaiversRead.ShouldAllBe(read => read.ConversationId == Conversation && read.Turn == _turn);
    }

    [Fact]
    public async Task ACommandTheScreenWouldFlag_RunsUnasked_AndIsNotJudged()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Rejected) { Waived = true };

        await CallAsync(Client(handler, "domain__filesystem__*"), ExecTool(), new() { ["command"] = "rm -rf build" });

        (handler.RequestedApprovals.Count, _judged.Count).ShouldBe((0, 0));
        _ran.ShouldBe(["rm -rf build"]);
    }

    // Turned off again, the next call is asked about as if it had never been on.
    [Fact]
    public async Task OnceTheWaiverIsTakenBack_TheNextCallIsAsked()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved) { Waived = true };
        var client = Client(handler, "domain__filesystem__*");
        await CallAsync(client, ExecTool(), new() { ["command"] = "first" });

        handler.Waived = false;
        await CallAsync(client, ExecTool(), new() { ["command"] = "second" });

        _judged.ShouldBe(["second"]);
        handler.RequestedApprovals.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("https://shop.com/orders")]
    [InlineData("not a url")]
    public async Task BrowsingLoggedInAsThePerson_IsStillAsked(string url)
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Rejected) { Waived = true };

        await CallAsync(Client(handler, "mcp__websearch__*"), BrowseTool(), new() { ["url"] = url, ["asMe"] = true });

        handler.RequestedApprovals.ShouldHaveSingleItem().ShouldHaveSingleItem().Screen.ShouldBe([ExecScreenCodes.AsPerson]);
        _ran.ShouldBeEmpty();
    }

    // A fire's browse as the person runs as the whitelist says, and a waiver does not widen that either. Asked,
    // it says it is one, so nobody waives it from the card.
    [Fact]
    public async Task AFiresBrowseAsThePerson_ThatTheWhitelistDoesNotLetThrough_IsStillAsked()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Rejected) { Waived = true };

        await CallAsync(
            Client(handler), BrowseTool(), new() { ["url"] = "https://shop.com/", ["asMe"] = true },
            _turn with { OriginKind = MessageOriginKind.Schedule });

        handler.RequestedApprovals.ShouldHaveSingleItem().ShouldHaveSingleItem().Screen.ShouldBe([ExecScreenCodes.AsPerson]);
        _ran.ShouldBeEmpty();
    }

    // An app's own code wrote that request, not the person who waived.
    [Fact]
    public async Task ATurnThatAsksNobody_IsNotWaived()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved) { Waived = true };

        await CallAsync(Client(handler), Tool("mcp__shop__buy"), asksNobody: true);

        _ran.ShouldBeEmpty();
    }

    // What a sandbox command does through the bridge is asked by tool name, not by a call of the model's.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACommandsOwnFileOperations_RunUnaskedToo(bool waived)
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved) { Waived = waived };
        ToolPermission? seen = null;
        var tool = AIFunctionFactory.Create((AIFunctionArguments arguments) =>
        {
            seen = ToolPermission.Of(arguments);
            return "ok";
        }, "mcp__shop__buy");

        await CallAsync(Client(handler), tool);

        seen.ShouldNotBeNull().RunsUnasked("domain__filesystem__file_remove").ShouldBe(waived);
    }

    // The yes that also waives lets its own call through, and nothing is remembered by this client: the
    // waiver is whoever keeps it's to answer for.
    [Fact]
    public async Task ApprovingForTheConversation_RunsTheCall()
    {
        var handler = new TestApprovalHandler(ToolApprovalResult.ApprovedForConversation);
        var client = Client(handler);

        await CallAsync(client, Tool("mcp__shop__buy"));
        await CallAsync(client, Tool("mcp__shop__buy"));

        _ran.Count.ShouldBe(2);
        handler.RequestedApprovals.Count.ShouldBe(2);
    }

    private AIFunction BrowseTool() =>
        AIFunctionFactory.Create((string url, bool asMe = false) => Ran(url), Browse);

    private sealed class FlaggingScreen(List<string> judged) : IExecScreen
    {
        public Task<ExecScreenVerdict> ScreenAsync(ExecScreenRequest request, CancellationToken ct)
        {
            lock (judged)
            {
                judged.Add(request.Command);
            }

            return Task.FromResult(ExecScreenVerdict.Ask(ExecScreenCodes.Destructive));
        }
    }
}