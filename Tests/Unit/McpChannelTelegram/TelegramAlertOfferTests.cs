using Domain.Alerts;
using Domain.DTOs.Channel;
using McpChannelTelegram.McpTools;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Tests.Unit.McpChannelTelegram;

// A timer with no satellite rings on its person's Telegram too: a message in their private chat with
// the bot — whose id is their own Telegram id — with one Dismiss button. Their tap dismisses it
// everywhere; anyone else's is refused; an alert that ended elsewhere says so.
public class TelegramAlertOfferTests : IDisposable
{
    private static readonly Account _alice = FakeTelegramAccounts.AccountOf("alice").Account;

    private readonly TelegramPollingHarness _harness = new();
    private readonly IServiceProvider _services;

    public TelegramAlertOfferTests() =>
        _services = new ServiceCollection()
            .AddSingleton(_harness.BotRegistry)
            .AddSingleton(_harness.CallbackRouter)
            .AddSingleton(_harness.Access)
            .AddSingleton<TimeProvider>(_harness.Time)
            .AddLogging()
            .BuildServiceProvider();

    private Task<string> OfferAsync(
        string alertId, Account owner, string agentId = TelegramPollingHarness.AgentId, int minutes = 2,
        CancellationToken ct = default) =>
        OfferAlertTool.RunAsync(new OfferAlertParams
        {
            AlertId = alertId,
            Owner = owner,
            Text = "pasta is ready",
            AgentId = agentId,
            RingsFor = TimeSpan.FromMinutes(minutes)
        }, _services, ct);

    [Fact]
    public async Task AnOfferedAlert_IsSentToItsOwnersPrivateChat_AndDismissedByTheirTapAlone()
    {
        var offered = OfferAsync(Guid.NewGuid().ToString("N"), _alice);

        await Eventually.Until(() => _harness.Sent.Count == 1, "the alert to be sent");
        var sent = _harness.Sent.ShouldHaveSingleItem();
        sent.ChatId.ShouldNotBeNull().Identifier.ShouldBe(TelegramPollingHarness.AliceId);
        sent.Text.ShouldContain("pasta is ready");
        await _harness.TapAsync(TelegramPollingHarness.BobId, "alert_dismiss");
        await Eventually.Settle();
        offered.IsCompleted.ShouldBeFalse();
        _harness.BotClient.Verify(b => b.SendRequest(
            It.Is<AnswerCallbackQueryRequest>(r => r.Text == "This alert isn't yours"),
            It.IsAny<CancellationToken>()), Times.Once);

        await _harness.TapAsync(TelegramPollingHarness.AliceId, "alert_dismiss");

        (await offered.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(ChannelProtocol.AlertDismissed);
        _harness.BotClient.Verify(b => b.SendRequest(
            It.Is<EditMessageTextRequest>(r => (r.Text ?? "").Contains("pasta is ready") && (r.Text ?? "").Contains("dismissed")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnAlertForSomeoneWithNoTelegram_IsNoAnswerAtOnce()
    {
        var offered = await OfferAsync(
            Guid.NewGuid().ToString("N"), new Account(FakeTelegramAccounts.Household, "user-nobody"));

        offered.ShouldBe(ChannelProtocol.NoAnswer);
        _harness.Sent.ShouldBeEmpty();
    }

    // Which chat is theirs could not be asked, or the message could not be sent: said as a failure, which the agent
    // tries again, and never as an answer, after which it does not.
    [Theory]
    [MemberData(nameof(NotNow))]
    public async Task AnAlertThatCouldNotBeShownJustNow_Fails(Exception? sending)
    {
        _harness.Accounts.Unreachable = sending is null;
        if (sending is not null)
        {
            SendsFailWith(sending);
        }

        var offered = OfferAsync(Guid.NewGuid().ToString("N"), _alice, minutes: 30);

        await Should.ThrowAsync<Exception>(() => offered.WaitAsync(TimeSpan.FromSeconds(5)));
        offered.IsFaulted.ShouldBeTrue();
    }

    public static TheoryData<Exception?> NotNow => new(
        null,
        new RequestException("the network is down"),
        new ApiRequestException("Internal Server Error", 500),
        new ApiRequestException("Too Many Requests: retry after 300", 429));

    // They never opened a chat with the bot, or blocked it: nothing to try again.
    [Theory]
    [InlineData(400, "Bad Request: chat not found")]
    [InlineData(403, "Forbidden: bot was blocked by the user")]
    public async Task AnAlertTelegramRefusesToSend_IsNoAnswerAtOnce(int status, string why)
    {
        SendsFailWith(new ApiRequestException(why, status));

        (await OfferAsync(Guid.NewGuid().ToString("N"), _alice, minutes: 30).WaitAsync(TimeSpan.FromSeconds(5)))
            .ShouldBe(ChannelProtocol.NoAnswer);
    }

    // Telegram holds back one bot and not the next, whose chat is as much theirs.
    [Fact]
    public async Task AnAlertOneBotCannotSendJustNow_IsSentByTheNext()
    {
        _harness.Households.SaveBots(
            new(FakeTelegramAccounts.Household, TelegramPollingHarness.AgentId, TelegramPollingHarness.JackToken),
            new(FakeTelegramAccounts.Household, "jonas", "1002:jonas-token"));
        _harness.BotRegistry.Replace(await _harness.Households.TelegramBotsAsync(CancellationToken.None));
        SendsFailWith(new ApiRequestException("Too Many Requests: retry after 300", 429));
        var sent = 0;
        _harness.OtherBots["1002:jonas-token"]
            .Setup(b => b.SendRequest(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => sent++)
            .ReturnsAsync(new Message { Id = 1, Date = DateTime.UtcNow, Chat = new Chat { Id = 1, Type = ChatType.Private } });

        var offered = OfferAsync(Guid.NewGuid().ToString("N"), _alice);

        await Eventually.Until(() => sent == 1, "the next bot to send it");
        offered.IsCompleted.ShouldBeFalse();
    }

    private void SendsFailWith(Exception failure) =>
        _harness.BotClient
            .Setup(b => b.SendRequest(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

    // Dismissed in the chat client first, or rung out, the message says what became of it and asks
    // nothing more.
    [Theory]
    [InlineData(true, "dismissed")]
    [InlineData(false, "stopped ringing")]
    public async Task AnAlertThatEndedElsewhere_SaysSoAndIsNoAnswerHere(bool dismissed, string said)
    {
        var alertId = Guid.NewGuid().ToString("N");
        var offered = OfferAsync(alertId, _alice);
        await Eventually.Until(() => _harness.Sent.Count == 1, "the alert to be sent");

        await SettleAlertTool.RunAsync(alertId, dismissed, _services, CancellationToken.None);

        (await offered.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(ChannelProtocol.NoAnswer);
        _harness.BotClient.Verify(b => b.SendRequest(
            It.Is<EditMessageTextRequest>(r => (r.Text ?? "").Contains("pasta is ready")
                                               && (r.Text ?? "").Contains(said)
                                               && r.ChatId.Identifier == TelegramPollingHarness.AliceId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // An alarm rings until it is stopped, and a message sounds once: it is sent again for as long as it rings, each
    // in place of the one before, so the chat holds one card with a button.
    [Fact]
    public async Task AnAlarm_IsSentAgainEveryTwoMinutes_InPlaceOfTheOneBefore_UntilItIsDismissed()
    {
        var offered = OfferAsync(Guid.NewGuid().ToString("N"), _alice, minutes: 30);
        await Eventually.Until(() => _harness.Sent.Count == 1, "the alarm to be sent");

        await RemindAsync();
        await Eventually.Until(() => _harness.Sent.Count == 2, "it to be sent again");
        await RemindAsync();
        await Eventually.Until(() => _harness.Sent.Count == 3, "and again");
        await Eventually.Until(() => Deleted.Count == 2, "the ones before to go");
        Deleted.ShouldBe([_harness.IdOf(_harness.Sent[0]), _harness.IdOf(_harness.Sent[1])]);
        await _harness.TapAsync(TelegramPollingHarness.AliceId, "alert_dismiss");

        (await offered.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe(ChannelProtocol.AlertDismissed);
        _harness.Time.Advance(AlertReminders.Every);
        await Eventually.Settle();
        _harness.Sent.Count.ShouldBe(3);
    }

    // One of them failing to go is that one's: the alarm is still theirs to stop, and the next goes.
    [Fact]
    public async Task ASendAgainThatFails_LeavesTheAlarmRinging_AndTheNextGoes()
    {
        var offered = OfferAsync(Guid.NewGuid().ToString("N"), _alice, minutes: 30);
        await Eventually.Until(() => _harness.Sent.Count == 1, "the alarm to be sent");
        var tried = 0;
        _harness.BotClient
            .Setup(b => b.SendRequest(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++tried == 1
                ? Task.FromException<Message>(new RequestException("the network is down"))
                : Task.FromResult(new Message { Id = 90, Date = DateTime.UtcNow, Chat = new Chat { Id = 1, Type = ChatType.Private } }));

        await RemindAsync();
        await Eventually.Until(() => tried == 1, "it to be tried again");
        await RemindAsync();

        await Eventually.Until(() => tried == 2, "the next to go");
        offered.IsCompleted.ShouldBeFalse();
    }

    // Stopped while a card is on its way: it lands with a button nobody waits on any more, so it is told too.
    [Fact]
    public async Task ACardThatLandsAfterTheAlarmEnded_SaysItEnded()
    {
        var alertId = Guid.NewGuid().ToString("N");
        var landing = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = 0;
        _harness.BotClient
            .Setup(b => b.SendRequest(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref sending);
                return landing.Task;
            });
        var offered = OfferAsync(alertId, _alice);
        await Eventually.Until(() => sending == 1, "the card to be on its way");

        await SettleAlertTool.RunAsync(alertId, dismissed: true, _services, CancellationToken.None);
        landing.SetResult(new Message { Id = 91, Date = DateTime.UtcNow, Chat = new Chat { Id = 1, Type = ChatType.Private } });

        (await offered.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe(ChannelProtocol.NoAnswer);
        await Eventually.Until(() => Edited.Any(edit => edit.MessageId == 91 && edit.Text!.Contains("dismissed")), "the card to say so");
    }

    // One alert for two people is a card in each one's own chat, and its end is said on both.
    [Fact]
    public async Task AnAlertForTwo_IsACardEach_AndItsEndIsSaidOnBoth()
    {
        var alertId = Guid.NewGuid().ToString("N");
        var alices = OfferAsync(alertId, _alice);
        var bobs = OfferAsync(alertId, FakeTelegramAccounts.AccountOf("bob").Account);
        await Eventually.Until(() => _harness.Sent.Count == 2, "a card to go to each");

        await SettleAlertTool.RunAsync(alertId, dismissed: true, _services, CancellationToken.None);

        (await Task.WhenAll(alices, bobs).WaitAsync(TimeSpan.FromSeconds(30))).ShouldAllBe(answer => answer == ChannelProtocol.NoAnswer);
        new[] { TelegramPollingHarness.AliceId, TelegramPollingHarness.BobId }.ToList().ForEach(chat =>
            _harness.BotClient.Verify(b => b.SendRequest(
                It.Is<EditMessageTextRequest>(r => (r.Text ?? "").Contains("dismissed") && r.ChatId.Identifier == chat),
                It.IsAny<CancellationToken>()), Times.Once));
    }

    // The agent that offered it is gone without a word: nobody is left to hear a tap, so the card offers none.
    [Fact]
    public async Task AnAlertCalledOffWithNothingSaid_NoLongerOffersItsButton()
    {
        using var agent = new CancellationTokenSource();
        var offered = OfferAsync(Guid.NewGuid().ToString("N"), _alice, ct: agent.Token);
        await Eventually.Until(() => _harness.Sent.Count == 1, "the alert to be sent");

        await agent.CancelAsync();

        (await offered.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe(ChannelProtocol.NoAnswer);
        _harness.BotClient.Verify(b => b.SendRequest(
            It.Is<EditMessageTextRequest>(r => (r.Text ?? "").Contains("stopped ringing")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A timer set through an agent with no bot of its own still reaches the person, by a bot that has.
    [Fact]
    public async Task AnAlertSetThroughAnAgentWithNoBot_IsSentByAnotherBot()
    {
        _ = OfferAsync(Guid.NewGuid().ToString("N"), _alice, agentId: "nabu");

        await Eventually.Until(() => _harness.Sent.Count == 1, "the alert to be sent");
        _harness.Sent.ShouldHaveSingleItem().ChatId.ShouldNotBeNull().Identifier.ShouldBe(TelegramPollingHarness.AliceId);
    }

    private async Task RemindAsync()
    {
        await _harness.Time.WaitForLiveAsync(AlertReminders.Every);
        _harness.Time.Advance(AlertReminders.Every);
    }

    private IReadOnlyList<int> Deleted => [.. Requests<DeleteMessageRequest>().Select(request => request.MessageId)];

    private IReadOnlyList<EditMessageTextRequest> Edited => Requests<EditMessageTextRequest>();

    private IReadOnlyList<T> Requests<T>() =>
        [.. _harness.BotClient.Invocations.ToList().Select(invocation => invocation.Arguments[0]).OfType<T>()];

    public void Dispose() => _harness.Dispose();
}