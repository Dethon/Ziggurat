using Domain.DTOs.Channel;
using Shouldly;
using Telegram.Bot.Types;

namespace Tests.Unit.McpChannelTelegram;

// /approvals is Telegram's switch for skipping a conversation's approvals: the sender's own, in that chat or
// thread, said back and never a turn.
public class TelegramApprovalsCommandTests : IDisposable
{
    private static readonly Account _alice = FakeTelegramAccounts.AccountOf("alice").Account;
    private static readonly Account _bob = FakeTelegramAccounts.AccountOf("bob").Account;

    private readonly TelegramPollingHarness _harness = new();

    [Fact]
    public async Task Off_WaivesTheSendersApprovals_InTheConversationTheirTurnsAreIn()
    {
        await _harness.ReceiveAsync();
        _harness.Enqueue(
            Update(TelegramPollingHarness.TextMessage("/approvals off")), Update(TelegramPollingHarness.TextMessage("hola")));

        await _harness.RunAsync();

        var turn = (await _harness.ReceiveAsync()).ShouldHaveSingleItem().Message.ShouldNotBeNull();
        turn.Content.ShouldBe("hola");
        _harness.Waivers.Kept.ShouldBe([(turn.ConversationId, turn.Principal!.Account!)]);
        _harness.Sent.ShouldHaveSingleItem().Text.ShouldContain("/approvals on");
    }

    [Fact]
    public async Task On_AsksThemAgain()
    {
        _harness.Enqueue(
            Update(TelegramPollingHarness.TextMessage("/approvals off")), Update(TelegramPollingHarness.TextMessage("/approvals ON")));

        await _harness.RunAsync();

        _harness.Waivers.Kept.ShouldBeEmpty();
        _harness.Sent[^1].Text.ShouldContain("Approvals are on");
    }

    [Fact]
    public async Task Alone_SaysWhichItIs_AndChangesNothing()
    {
        _harness.Enqueue(
            Update(TelegramPollingHarness.TextMessage("/approvals")), Update(TelegramPollingHarness.TextMessage("/approvals off")),
            Update(TelegramPollingHarness.TextMessage("/approvals")), Update(TelegramPollingHarness.TextMessage("/approvals maybe")));

        await _harness.RunAsync();

        _harness.Sent.Select(s => s.Text.Split(':')[0]).Take(3)
            .ShouldBe(["Approvals are on for you here", "Approvals are off for you here", "Approvals are off for you here"]);
        _harness.Sent[3].Text.ShouldContain("/approvals maybe");
        _harness.Waivers.Kept.Count.ShouldBe(1);
    }

    // In a group everybody else is still asked.
    [Fact]
    public async Task InAGroup_ItIsTheSendersAlone()
    {
        _harness.Accounts.Bind(TelegramPollingHarness.FamilyGroup);
        _harness.Enqueue(Update(TelegramPollingHarness.GroupMessage(
            "/approvals@jack_bot off", username: "bob", userId: TelegramPollingHarness.BobId)));

        await _harness.RunAsync();

        _harness.Waivers.Kept.ShouldHaveSingleItem().Person.ShouldBe(_bob);
        _harness.Waivers.Kept.ShouldNotContain(kept => kept.Person == _alice);
    }

    [Fact]
    public async Task ThatCannotBeKeptJustNow_IsSaid()
    {
        _harness.Waivers.Away = true;
        _harness.Enqueue(Update(TelegramPollingHarness.TextMessage("/approvals off")));

        await _harness.RunAsync();

        _harness.Sent.ShouldHaveSingleItem().Text.ShouldContain("Try again");
    }

    private static Update Update(Message message) => new() { Id = 1, Message = message };

    public void Dispose() => _harness.Dispose();
}