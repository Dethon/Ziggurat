using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

// A timer ringing on its person's channels is shown on every chat client they have open, wherever
// they are, and pushed to their devices; dismissed from any of them it stops on all of them, and an
// alert that ended elsewhere stops here.
public class AlertServiceTests
{
    private static readonly Account _fran = new("home", "fran");
    private static readonly Account _laura = new("home", "laura");

    private readonly Mock<IHubNotificationSender> _hub = new();
    private readonly Mock<IPushNotificationService> _push = new();
    private readonly ArmedClock _clock = new();
    private readonly AlertService _sut;

    public AlertServiceTests() =>
        _sut = new AlertService(_hub.Object, _push.Object, _clock, NullLogger<AlertService>.Instance);

    private static OfferAlertParams Low(string alertId) => Pasta(alertId) with
    {
        Text = "Glucose is low",
        Kind = AnnounceKind.Alarm,
        RingsFor = TimeSpan.FromMinutes(30)
    };

    private int Pushed => _push.Invocations.Count;

    private static OfferAlertParams Pasta(string alertId) => new()
    {
        AlertId = alertId,
        Owner = _fran,
        Text = "pasta is ready",
        AgentId = "jonas",
        RingsFor = TimeSpan.FromMinutes(2)
    };

    [Fact]
    public void AnOfferedAlert_GoesToItsOwnersConnectionsAndDevices()
    {
        var alertId = Guid.NewGuid().ToString("N");

        _ = _sut.OfferAlertAsync(Pasta(alertId), CancellationToken.None);

        _hub.Verify(hub => hub.SendToGroupAsync(
                "account:fran", "OnAlertOffered",
                It.Is<AlertOfferedNotification>(n => n.AlertId == alertId && n.Text == "pasta is ready"),
                It.IsAny<CancellationToken>()),
            Times.Once);
        // Pushed whether or not a chat client is open: an alarm must reach a phone in a pocket. One out of
        // reach until it rang out is not told of it then: an alert never rings late.
        _push.Verify(push => push.SendToEveryPhoneAsync(
                _fran,
                It.Is<PushNotice>(n => n.Body == "pasta is ready" && n.HeldFor == TimeSpan.FromMinutes(2)),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _sut.OfferedTo(_fran).ShouldHaveSingleItem().AlertId.ShouldBe(alertId);
        _sut.OfferedTo(_laura).ShouldBeEmpty();
    }

    // An alarm rings until it is stopped, and a notification sounds once: their phones are told again for as long as
    // it rings, each naming the alert so it takes the place of the one before, and no more once it is dismissed.
    [Fact]
    public async Task AnAlarm_IsPushedAgainEveryTwoMinutes_UntilItIsDismissed()
    {
        var alertId = Guid.NewGuid().ToString("N");
        var offered = _sut.OfferAlertAsync(Low(alertId), CancellationToken.None);
        await Eventually.Until(() => Pushed == 1, "the first push");

        await _clock.WaitForLiveAsync(AlertReminders.Every);
        _clock.Advance(AlertReminders.Every);
        await Eventually.Until(() => Pushed == 2, "the second push");
        _push.Verify(push => push.SendToEveryPhoneAsync(
            _fran, It.Is<PushNotice>(n => n.AlertId == alertId && n.HeldFor == AlertReminders.Every), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        await _sut.DismissAsync(alertId, _fran);
        (await offered).ShouldBe(ChannelProtocol.AlertDismissed);
        _clock.Advance(AlertReminders.Every);
        await Eventually.Settle();

        Pushed.ShouldBe(2);
    }

    [Fact]
    public async Task ATimer_IsPushedOnce()
    {
        _ = _sut.OfferAlertAsync(Pasta(Guid.NewGuid().ToString("N")), CancellationToken.None);
        await Eventually.Until(() => Pushed == 1, "the push");

        _clock.Advance(AlertReminders.Every);
        await Eventually.Settle();

        Pushed.ShouldBe(1);
    }

    // A push service that does not answer keeps nobody ringing: their dismissal is answered meanwhile.
    [Fact]
    public async Task APushThatHangs_DoesNotHoldUpTheDismissal()
    {
        var alertId = Guid.NewGuid().ToString("N");
        _push.Setup(push => push.SendToEveryPhoneAsync(It.IsAny<Account>(), It.IsAny<PushNotice>(), It.IsAny<CancellationToken>()))
            .Returns((Account _, PushNotice _, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct));
        var offered = _sut.OfferAlertAsync(Low(alertId), CancellationToken.None);
        await Eventually.Until(() => Pushed == 1, "the push");

        (await _sut.DismissAsync(alertId, _fran)).ShouldBeTrue();

        (await offered.WaitAsync(TimeSpan.FromSeconds(60))).ShouldBe(ChannelProtocol.AlertDismissed);
    }

    [Fact]
    public async Task ItsOwnersDismissal_IsTheOffersAnswer_AndTakesItOffEveryOneOfTheirClients()
    {
        var alertId = Guid.NewGuid().ToString("N");
        var offered = _sut.OfferAlertAsync(Pasta(alertId), CancellationToken.None);

        (await _sut.DismissAsync(alertId, _fran)).ShouldBeTrue();

        (await offered).ShouldBe(ChannelProtocol.AlertDismissed);
        _hub.Verify(hub => hub.SendToGroupAsync(
                "account:fran", "OnAlertSettled",
                It.Is<AlertSettledNotification>(n => n.AlertId == alertId && n.Dismissed),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _sut.OfferedTo(_fran).ShouldBeEmpty();
    }

    // An alert is its person's: somebody else's dismissal answers nothing and it keeps ringing.
    [Fact]
    public async Task AnotherPersonsDismissal_IsRefused_AndTheAlertKeepsRinging()
    {
        var alertId = Guid.NewGuid().ToString("N");
        var offered = _sut.OfferAlertAsync(Pasta(alertId), CancellationToken.None);

        (await _sut.DismissAsync(alertId, _laura)).ShouldBeFalse();
        (await _sut.DismissAsync(alertId, new Account("elsewhere", "fran"))).ShouldBeFalse();

        offered.IsCompleted.ShouldBeFalse();
        _sut.OfferedTo(_fran).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnAlertSettledElsewhere_IsNoAnswerHere_AndIsTakenOffItsOwnersClients()
    {
        var alertId = Guid.NewGuid().ToString("N");
        var offered = _sut.OfferAlertAsync(Pasta(alertId), CancellationToken.None);

        await _sut.SettleAlertAsync(alertId, dismissed: true);

        (await offered).ShouldBe(ChannelProtocol.NoAnswer);
        _hub.Verify(hub => hub.SendToGroupAsync(
                "account:fran", "OnAlertSettled",
                It.Is<AlertSettledNotification>(n => n.AlertId == alertId && n.Dismissed),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _sut.OfferedTo(_fran).ShouldBeEmpty();
        (await _sut.DismissAsync(alertId, _fran)).ShouldBeFalse();
    }

    // One alert rings for each of its people under the one id: each dismisses their own, and its end is everybody's.
    [Fact]
    public async Task AnAlertForTwo_RingsForEach_AndItsEndTakesItOffBoth()
    {
        var alertId = Guid.NewGuid().ToString("N");
        var hers = _sut.OfferAlertAsync(Pasta(alertId) with { Owner = _laura }, CancellationToken.None);
        var theirs = _sut.OfferAlertAsync(Pasta(alertId), CancellationToken.None);
        _sut.OfferedTo(_fran).ShouldHaveSingleItem();
        _sut.OfferedTo(_laura).ShouldHaveSingleItem();

        (await _sut.DismissAsync(alertId, _laura)).ShouldBeTrue();
        (await hers).ShouldBe(ChannelProtocol.AlertDismissed);
        theirs.IsCompleted.ShouldBeFalse();
        await _sut.SettleAlertAsync(alertId, dismissed: true);

        (await theirs).ShouldBe(ChannelProtocol.NoAnswer);
        _sut.OfferedTo(_fran).ShouldBeEmpty();
    }

    // An agent that began again while it rang offers it again before the first offer's call is seen to be gone. It
    // rings on, and is the new agent's to be told of.
    [Fact]
    public async Task AnAlertOfferedAgain_RingsOn_AndAnswersTheNewOffer()
    {
        var alertId = Guid.NewGuid().ToString("N");
        using var gone = new CancellationTokenSource();
        var before = _sut.OfferAlertAsync(Pasta(alertId), gone.Token);

        var again = _sut.OfferAlertAsync(Pasta(alertId), CancellationToken.None);
        await gone.CancelAsync();
        // Whichever of the two ends it first.
        await Task.WhenAny(before);

        _sut.OfferedTo(_fran).ShouldHaveSingleItem();
        (await _sut.DismissAsync(alertId, _fran)).ShouldBeTrue();
        (await again).ShouldBe(ChannelProtocol.AlertDismissed);
    }

    // The relay calling the offer off — it rang out, or the agent is stopping — takes it down too.
    [Fact]
    public async Task AnOfferCalledOff_IsTakenOffItsOwnersClients()
    {
        var alertId = Guid.NewGuid().ToString("N");
        using var calling = new CancellationTokenSource();
        var offered = _sut.OfferAlertAsync(Pasta(alertId), calling.Token);

        await calling.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(offered);
        _hub.Verify(hub => hub.SendToGroupAsync(
                "account:fran", "OnAlertSettled",
                It.Is<AlertSettledNotification>(n => n.AlertId == alertId),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _sut.OfferedTo(_fran).ShouldBeEmpty();
    }
}