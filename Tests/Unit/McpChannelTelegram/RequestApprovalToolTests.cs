using System.Text.RegularExpressions;
using Domain.DTOs;
using Domain.DTOs.Channel;
using McpChannelTelegram.McpTools;
using McpChannelTelegram.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Telegram.Bot.Requests;

namespace Tests.Unit.McpChannelTelegram;

public class RequestApprovalToolTests : IDisposable
{
    private static readonly IReadOnlyList<ToolApprovalRequest> _aRequest =
        [new ToolApprovalRequest(null, "tool", new Dictionary<string, object?>())];

    private readonly TelegramPollingHarness _harness = new();
    private readonly IServiceProvider _services;

    public RequestApprovalToolTests()
    {
        _harness.BotRegistry.RegisterChat(100, _harness.Bot);

        _services = new ServiceCollection()
            .AddSingleton(_harness.BotRegistry)
            .AddSingleton(_harness.CallbackRouter)
            .AddSingleton(_harness.Access)
            .BuildServiceProvider();
    }

    private static ConversationContext Turn(string userId, MessageOriginKind? originKind) =>
        new(TelegramPollingHarness.AgentId, "100:100", userId, new ReplyTarget("telegram", "100:100"), OriginKind: originKind);

    [Fact]
    public async Task McpRun_ForAFire_AnyLinkedMemberOfTheChatsHouseholdAnswers()
    {
        _harness.Accounts.Link(100, "carol");
        var turn = Turn("alice", MessageOriginKind.Schedule);

        var approval = RequestApprovalTool.RunAsync("100:100", _aRequest, turn, _services);
        await _harness.TapAsync(fromUserId: TelegramPollingHarness.BobId, "tool_approve");

        (await approval.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe("approved");
    }

    // Nobody unlinked answers a fire's approval, nor anybody of another household.
    [Theory]
    [InlineData(99)]
    [InlineData(7)]
    public async Task McpRun_ForAFire_ATapFromOutsideTheHouseholdLeavesItPending(long tapper)
    {
        _harness.Accounts.Link(100, "carol");
        _harness.Accounts.Link(7, "marta", household: "household-elsewhere");
        var turn = Turn("alice", MessageOriginKind.Schedule);

        var approval = RequestApprovalTool.RunAsync("100:100", _aRequest, turn, _services);
        await _harness.TapAsync(tapper, "tool_approve");

        await Eventually.Settle();
        approval.IsCompleted.ShouldBeFalse();
    }

    // A group's fire is the household's the group is bound to.
    [Fact]
    public async Task McpRun_ForAFireInABoundGroup_AnyLinkedMemberAnswers()
    {
        _harness.BotRegistry.RegisterChat(TelegramPollingHarness.FamilyGroup, _harness.Bot);
        _harness.Accounts.Bind(TelegramPollingHarness.FamilyGroup);
        var conversation = $"{TelegramPollingHarness.FamilyGroup}:{TelegramPollingHarness.FamilyGroup}";
        var turn = new ConversationContext(TelegramPollingHarness.AgentId, conversation, "alice",
            new ReplyTarget("telegram", conversation), OriginKind: MessageOriginKind.Schedule);

        var approval = RequestApprovalTool.RunAsync(conversation, _aRequest, turn, _services);
        await _harness.TapAsync(fromUserId: TelegramPollingHarness.BobId, "tool_reject");

        (await approval.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe("denied");
    }

    // A chat no household holds — an unbound group, a stranger's private chat — has nobody to ask.
    [Fact]
    public async Task McpRun_ForAFireInAChatNoHouseholdHolds_NobodyAnswers()
    {
        var turn = Turn("alice", MessageOriginKind.Schedule);

        var approval = RequestApprovalTool.RunAsync("100:100", _aRequest, turn, _services);
        await _harness.TapAsync(fromUserId: TelegramPollingHarness.BobId, "tool_approve");

        await Eventually.Settle();
        approval.IsCompleted.ShouldBeFalse();
    }

    // A Telegram tool should never receive another channel's address; when it does, the error
    // names the value instead of an unguarded parse throwing whatever it throws.
    [Fact]
    public async Task McpRun_SomeOtherChannelsAddress_IsRefusedNamingTheValue()
    {
        IReadOnlyList<ToolApprovalRequest> requests = [new ToolApprovalRequest(null, "tool", new Dictionary<string, object?>())];

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => RequestApprovalTool.RunAsync("kitchen-satellite", requests, null, _services));

        ex.Message.ShouldContain("kitchen-satellite");
        ex.Message.ShouldContain("conversation identity");
    }

    // A group's copy is read by everyone in it, so its reason speaks of the person who asked: "logged
    // in as you" read to the group as being about each of them (pass 9's note, still so in pass 20).
    // The asker's private copy keeps "you".
    [Fact]
    public async Task McpRun_AQuestionAskedInAGroup_SaysWhyAsThePersonWhoAsked()
    {
        _harness.BotRegistry.RegisterChat(TelegramPollingHarness.FamilyGroup, _harness.Bot);
        IReadOnlyList<ToolApprovalRequest> requests =
        [
            new ToolApprovalRequest(null, "mcp__websearch__web_browse", new Dictionary<string, object?> { ["asMe"] = true })
            {
                Screen = [ExecScreenCodes.AsPerson]
            }
        ];
        var group = $"{TelegramPollingHarness.FamilyGroup}:{TelegramPollingHarness.FamilyGroup}";
        var turn = new ConversationContext(TelegramPollingHarness.AgentId, group, "alice", new ReplyTarget("telegram", group));

        var asked = RequestApprovalTool.RunAsync(group, requests, turn, _services);

        await Eventually.Until(() => _harness.Sent.Any(m => m.ChatId?.Identifier == TelegramPollingHarness.FamilyGroup), "the group is asked");
        _harness.Sent.Single(m => m.ChatId?.Identifier == TelegramPollingHarness.FamilyGroup).Text
            .ShouldEndWith("<i>Why you're asked: It would browse this site logged in as the person who asked.</i>");
        asked.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public void ApprovalMessage_ForItsAsker_SaysWhyAsThem()
    {
        var request = new ToolApprovalRequest(null, "mcp__websearch__web_browse", new Dictionary<string, object?>())
        {
            Screen = [ExecScreenCodes.AsPerson]
        };

        ApprovalCallbackRouter.FormatApprovalMessage([request])
            .ShouldEndWith("<i>Why you're asked: It would browse this site logged in as you.</i>");
    }

    // Read to be agreed to, so its lines are kept, and none of the model's own words stand for it.
    [Fact]
    public void ApprovalMessage_OfACallThatSaysWhatItWouldDo_ShowsThat_AndNotTheArguments()
    {
        ApprovalCallbackRouter.FormatApprovalMessage([Sending("Hi <Ana>,\n\nThursday works.")]).ReplaceLineEndings("\n").ShouldBe(
            """
            <b>🔧 Approval Required:</b> <code>exec</code>
            <b>Send this message?</b>
            <i>To:</i> ana@example.com
            <blockquote>Hi &lt;Ana&gt;,

            Thursday works.</blockquote>
            <i>Why you're asked: You're asked about this every time, whatever you approved before.</i>
            """);
    }

    // Telegram counts what is read and not the tags, and refuses the message whole past its limit.
    [Fact]
    public void ApprovalMessage_OfALongText_FitsAndSaysHowMuchItLeavesOut()
    {
        var message = ApprovalCallbackRouter.FormatApprovalMessage([Sending(new string('&', 10_000))]);

        System.Net.WebUtility.HtmlDecode(Regex.Replace(message, "<[^>]+>", "")).Length.ShouldBeInRange(3500, 4096);
        var shown = Regex.Count(message, "&amp;");
        message.ShouldContain($"<i>[{10_000 - shown:N0} more characters are not shown]</i>");
    }

    private static ToolApprovalRequest Sending(string text) =>
        new(null, "domain__filesystem__exec", new Dictionary<string, object?> { ["command"] = "./send" })
        {
            Screen = [ExecScreenCodes.EachTime],
            Shows = new CallPreview("Send this message?", [new CallPreviewFact("To", "ana@example.com")]) { Text = text }
        };

    // A request the screen had no part in carries no reason line.
    [Fact]
    public void ApprovalMessage_WithoutScreen_IsUnchanged()
    {
        var request = new ToolApprovalRequest(null, "mcp__server__tool", new Dictionary<string, object?> { ["q"] = "x" });

        ApprovalCallbackRouter.FormatApprovalMessage([request]).ShouldBe(
            $"<b>🔧 Approval Required:</b> <code>tool</code>{Environment.NewLine}<blockquote expandable><i>q:</i> x</blockquote>");
    }

    public void Dispose() => _harness.Dispose();
}