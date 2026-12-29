using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Domain.Monitor;
using Infrastructure.Clients.Channels;
using Infrastructure.Timers;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// A timer with no satellite rings on its person's channels: the agent offers what the timers server
// raised on every other channel, and the first dismissal — or the timers server stopping it —
// settles it everywhere, as an approval settles.
public class AlertRelayTests
{
    private static readonly Account _fran = new("home", "fran");
    private static readonly Account _laura = new("home", "laura");

    private static readonly TimeSpan _timerRings = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _alarmRings = TimeSpan.FromMinutes(30);

    // How long a channel that did not take what it was asked is left alone.
    private static readonly TimeSpan _askAgain = TimeSpan.FromSeconds(30);

    private readonly ArmedClock _clock = new();

    private ChannelAlertNotification Pasta() => new()
    {
        AlertId = ChannelAlertNotification.NewId(),
        TenantId = _fran.TenantId,
        People = [_fran],
        Text = "pasta is ready",
        Kind = AnnounceKind.Timer,
        AgentId = "jonas",
        EndsAt = _clock.GetUtcNow() + _timerRings,
        ChannelsFrom = _clock.GetUtcNow()
    };

    private ChannelAlertNotification Low() => Pasta() with
    {
        Text = "Glucose is low",
        Kind = AnnounceKind.Alarm,
        EndsAt = _clock.GetUtcNow() + _alarmRings
    };

    private (Task Running, CancellationTokenSource Stop) Run(params AlertChannel[] channels) =>
        Run(new RingingAlerts(_clock), channels);

    private (Task Running, CancellationTokenSource Stop) Run(RingingAlerts ringing, params AlertChannel[] channels)
    {
        var stop = new CancellationTokenSource();
        var running = new AlertRelay(ConnectionSet.Of<IAlertChannel>(channels), ringing, NullLogger<AlertRelay>.Instance, _clock).RunAsync(stop.Token);
        return (running, stop);
    }

    // A household's own servers are its own devices: an alert rings on the deployment's channels and
    // its owner's household's own connections, never on another household's, and a dismissal there
    // settles it.
    [Fact]
    public async Task AnAlert_RingsOnlyOnTheDeploymentsChannelsAndItsOwnersHouseholds()
    {
        var timers = new AlertChannel("timers");
        var webchat = new AlertChannel("signalr");
        var homeOwn = new AlertChannel("voice") { Household = ChannelHousehold.Own("home", home: true) };
        var casaOwn = new AlertChannel("voice") { Household = ChannelHousehold.Own("casa", home: false) };
        var (running, stop) = Run(timers, webchat, homeOwn, casaOwn);
        var pasta = Pasta();

        timers.Raise(new AlertSignal.Ring(pasta));
        await Eventually.Until(() => webchat.Offered.Count == 1 && homeOwn.Offered.Count == 1, "the offers to go out");
        homeOwn.Dismiss();
        await Eventually.Until(
            () => timers.Settled.Count == 1 && webchat.Settled.Count > 0, "the dismissal settles it at its origin, and is told");

        casaOwn.Offered.ShouldBeEmpty();
        casaOwn.Settled.ShouldBeEmpty();
        webchat.Settled.ShouldHaveSingleItem().ShouldBe((pasta.AlertId, true));
        await stop.CancelAsync();
        await running;
    }

    // One of the channels is a household's own, and its tunnel is paused: it cannot be told until it is
    // back. Every other one is told at once, and the next alert rings meanwhile.
    [Fact]
    public async Task AChannelThatCannotBeToldYet_HoldsUpNoOtherAndNoOtherAlert()
    {
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timers = new AlertChannel("timers");
        var voice = new AlertChannel("voice") { Settling = back.Task };
        var telegram = new AlertChannel("telegram");
        var webchat = new AlertChannel("signalr");
        var (running, stop) = Run(timers, voice, telegram, webchat);

        timers.Raise(new AlertSignal.Ring(Pasta()));
        await Eventually.Until(() => telegram.Offered.Count == 1 && webchat.Offered.Count == 1, "the offers to go out");
        telegram.Dismiss();
        await Eventually.Until(() => webchat.Settled.Count == 1 && timers.Settled.Count == 1, "every other channel is told");
        voice.Settled.ShouldBeEmpty();
        timers.Raise(new AlertSignal.Ring(Pasta()));
        await Eventually.Until(() => webchat.Offered.Count == 2, "the next alert rings");

        back.SetResult();
        await Eventually.Until(() => voice.Settled.Count >= 1, "and it is told once it is back");
        await stop.CancelAsync();
        await running;
    }

    // Dismissed on a satellite as it was being raised for its person's channels: the stop comes over another
    // connection than the alert, and can come first.
    [Fact]
    public async Task AnAlertStoppedBeforeItArrives_RingsNowhere_AndItsOriginIsToldItWasDismissed()
    {
        var timers = new AlertChannel("timers");
        var voice = new AlertChannel("voice");
        var webchat = new AlertChannel("signalr");
        var ringing = new RingingAlerts(_clock);
        var (running, stop) = Run(ringing, timers, voice, webchat);
        var (pasta, rice) = (Pasta(), Pasta());

        voice.Raise(new AlertSignal.Stop(pasta.AlertId));
        voice.Raise(new AlertSignal.Stop(rice.AlertId));
        await Eventually.Until(() => ringing.Remembers(rice.AlertId), "the stops to be heard");
        timers.Raise(new AlertSignal.Ring(pasta));
        await Eventually.Until(() => timers.Settled.Count == 1, "its origin to be told");

        timers.Settled.ShouldHaveSingleItem().ShouldBe((pasta.AlertId, true));
        webchat.Offered.ShouldBeEmpty();

        // Most stops are of an alert no channel ever rings, so none is remembered for longer than one can ring.
        _clock.Advance(RingPlan.Longest);
        voice.Raise(new AlertSignal.Stop(Pasta().AlertId));
        await Eventually.Until(() => !ringing.Remembers(rice.AlertId), "the old stop to be forgotten");
        await stop.CancelAsync();
        await running;
    }

    // An agent that began again is handed an alert more than once: the copy that waited for it, and the one raised
    // again as it came. All of them were stopped by the one stop.
    [Fact]
    public async Task EveryCopyOfAnAlertStoppedBeforeItArrives_RingsNowhere()
    {
        var sugary = new AlertChannel("sugary");
        var voice = new AlertChannel("voice");
        var webchat = new AlertChannel("signalr");
        var ringing = new RingingAlerts(_clock);
        var (_, stop) = Run(ringing, sugary, voice, webchat);
        var low = Low();

        voice.Raise(new AlertSignal.Stop(low.AlertId));
        await Eventually.Until(() => ringing.Remembers(low.AlertId), "the stop to be heard");
        sugary.Raise(new AlertSignal.Ring(low));
        await Eventually.Until(() => sugary.Settled.Count == 1, "its origin to be told");
        sugary.Raise(new AlertSignal.Ring(low));
        await Eventually.Settle();

        webchat.Offered.ShouldBeEmpty();
        await stop.CancelAsync();
    }

    // Its server may be told late that it ended, and raise it again meanwhile.
    [Fact]
    public async Task ACopyOfAnAlertThatEnded_RingsNoMore()
    {
        var sugary = new AlertChannel("sugary");
        var webchat = new AlertChannel("signalr");
        var (_, stop) = Run(sugary, webchat);
        var low = Low();
        sugary.Raise(new AlertSignal.Ring(low));
        await Eventually.Until(() => webchat.Offered.Count == 1, "the offer to go out");
        webchat.Dismiss();
        await Eventually.Until(() => sugary.Settled.Count == 1, "its origin to be told");

        sugary.Raise(new AlertSignal.Ring(low));
        await Eventually.Settle();

        webchat.Offered.Count.ShouldBe(1);
        await stop.CancelAsync();
    }

    [Fact]
    public async Task ARaisedAlert_IsOfferedOnEveryOtherChannel_AndTheFirstDismissalSettlesTheRest()
    {
        var timers = new AlertChannel("timers");
        var webchat = new AlertChannel("signalr");
        var telegram = new AlertChannel("telegram");
        var (_, stop) = Run(timers, webchat, telegram);
        var pasta = Pasta();

        timers.Raise(new AlertSignal.Ring(pasta));
        await Eventually.Until(() => webchat.Offered.Count == 1 && telegram.Offered.Count == 1, "the offers to go out");
        webchat.Dismiss();

        await Eventually.Until(() => telegram.Settled.Count == 1 && timers.Settled.Count == 1, "the others to be settled");
        telegram.Settled.ShouldHaveSingleItem().ShouldBe((pasta.AlertId, true));
        timers.Settled.ShouldHaveSingleItem().ShouldBe((pasta.AlertId, true));
        await Eventually.Until(() => telegram.CalledOff, "the Telegram offer to stop waiting");
        timers.Offered.ShouldBeEmpty();
        webchat.Offered.ShouldHaveSingleItem().ShouldBe(new OfferAlertParams
        {
            AlertId = pasta.AlertId,
            Owner = _fran,
            Text = "pasta is ready",
            AgentId = "jonas",
            RingsFor = _timerRings
        });
        await stop.CancelAsync();
    }

    // Asked for by one of its people, whoever raised it: every channel still showing it stops, and so does what waits
    // out the satellites' time with it. A timer is the household's, so anyone there stops anybody's; an alarm on
    // somebody's channels is theirs, and nobody else at home is told it rings.
    [Fact]
    public async Task WhatRingsOnTheChannels_IsStoppedAtTheWordOfWhoseItIs()
    {
        var timers = new AlertChannel("timers");
        var sugary = new AlertChannel("sugary");
        var webchat = new AlertChannel("signalr");
        var stop = new CancellationTokenSource();
        var relay = new AlertRelay(
            ConnectionSet.Of<IAlertChannel>([timers, sugary, webchat]), new RingingAlerts(_clock), NullLogger<AlertRelay>.Instance, _clock);
        _ = relay.RunAsync(stop.Token);
        var (pasta, tea, low) = (
            Pasta(),
            Pasta() with { AlertId = "tea", People = [_laura], Text = "tea" },
            Low() with { AlertId = "low", ChannelsFrom = _clock.GetUtcNow() + Alert.UnansweredAfter });
        timers.Raise(new AlertSignal.Ring(pasta));
        timers.Raise(new AlertSignal.Ring(tea));
        sugary.Raise(new AlertSignal.Ring(low));
        await Eventually.Until(() => webchat.Offered.Count == 2, "the offers to go out");
        await _clock.WaitForLiveAsync(Alert.UnansweredAfter);

        (await relay.DismissAsync(new AlertDismissal("elsewhere", new Account("elsewhere", "fran")))).ShouldBeEmpty();
        (await relay.DismissAsync(new AlertDismissal("home", _laura))).ShouldBe(
            [new DismissedAlert(pasta.Text, pasta.Kind), new DismissedAlert(tea.Text, tea.Kind)], ignoreOrder: true);
        (await relay.DismissAsync(new AlertDismissal("home", null))).ShouldBeEmpty();
        await Eventually.Until(() => webchat.Settled.Count == 2, "the timers to be settled");
        (await relay.DismissAsync(new AlertDismissal("home", _fran))).ShouldBe([new DismissedAlert(low.Text, low.Kind)]);

        await Eventually.Until(() => webchat.Settled.Count == 3 && sugary.Settled.Count == 3, "everything to be settled");
        webchat.Settled.ShouldBe([(pasta.AlertId, true), (tea.AlertId, true), (low.AlertId, true)], ignoreOrder: true);
        (await relay.DismissAsync(new AlertDismissal("home", _fran))).ShouldBeEmpty();
        await stop.CancelAsync();
    }

    // Whoever speaks at a satellite unknown is of the household all the same.
    [Fact]
    public async Task ATimerOnSomebodysChannels_IsStoppedByAGuestAtHome()
    {
        var timers = new AlertChannel("timers");
        var webchat = new AlertChannel("signalr");
        var stop = new CancellationTokenSource();
        var relay = new AlertRelay(
            ConnectionSet.Of<IAlertChannel>([timers, webchat]), new RingingAlerts(_clock), NullLogger<AlertRelay>.Instance, _clock);
        _ = relay.RunAsync(stop.Token);
        var pasta = Pasta();
        timers.Raise(new AlertSignal.Ring(pasta));
        await Eventually.Until(() => webchat.Offered.Count == 1, "the offer to go out");

        (await relay.DismissAsync(new AlertDismissal("home", null))).ShouldBe([new DismissedAlert(pasta.Text, pasta.Kind)]);

        await Eventually.Until(() => webchat.Settled.Count == 1, "the channel to be told");
        await stop.CancelAsync();
    }

    // It rang on the household's satellites too, and somebody stopped it there: the voice server says
    // so, every channel showing it stops, and the server that raised it holds it as ringing no more.
    [Fact]
    public async Task AnAlertStoppedAtASatellite_IsSettledOnEveryChannelAndAtItsOrigin()
    {
        var timers = new AlertChannel("timers");
        var webchat = new AlertChannel("signalr");
        var voice = new AlertChannel("voice") { Household = ChannelHousehold.Own("home", home: true) };
        var (_, stop) = Run(timers, webchat, voice);
        var pasta = Pasta();

        timers.Raise(new AlertSignal.Ring(pasta));
        await Eventually.Until(() => webchat.Offered.Count == 1, "the offer to go out");
        voice.Raise(new AlertSignal.Stop(pasta.AlertId));

        await Eventually.Until(() => webchat.Settled.Count == 1 && timers.Settled.Count == 1, "everything to be settled");
        webchat.Settled.ShouldHaveSingleItem().ShouldBe((pasta.AlertId, true));
        timers.Settled.ShouldHaveSingleItem().ShouldBe((pasta.AlertId, true));
        await stop.CancelAsync();
    }

    // One alert for two people, a sensor's wearer and whoever wrote the watch: each is told wherever they are, and
    // either's dismissal is everybody's.
    [Fact]
    public async Task AnAlertForTwo_IsOfferedToEach_AndOnesDismissalEndsTheOthersToo()
    {
        var sugary = new AlertChannel("sugary");
        var webchat = new AlertChannel("signalr");
        var telegram = new AlertChannel("telegram");
        var (_, stop) = Run(sugary, webchat, telegram);
        var low = Low() with { People = [_fran, _laura] };

        sugary.Raise(new AlertSignal.Ring(low));
        await Eventually.Until(() => webchat.Offered.Count == 2 && telegram.Offered.Count == 2, "the offers to go out");
        webchat.Offered.Select(offer => offer.Owner).ShouldBe([_fran, _laura], ignoreOrder: true);
        telegram.Dismiss();

        // The one it was dismissed on as well, which shows it to the other.
        await Eventually.Until(
            () => sugary.Settled.Count == 1 && webchat.Settled.Count > 0 && telegram.Settled.Count > 0, "every channel to be told");
        webchat.Settled.ShouldHaveSingleItem().ShouldBe((low.AlertId, true));
        telegram.Settled.ShouldHaveSingleItem().ShouldBe((low.AlertId, true));
        await stop.CancelAsync();
    }

    // The satellites have it to themselves first. Nobody stopped it there, so its people are told, for what is
    // left of it.
    [Fact]
    public async Task AnAlarmNobodyStopsAtTheSatellites_IsOfferedOnceTheirTimeIsUp_ForWhatIsLeft()
    {
        var sugary = new AlertChannel("sugary");
        var webchat = new AlertChannel("signalr");
        var (_, stop) = Run(sugary, webchat);
        var low = Low() with { ChannelsFrom = _clock.GetUtcNow() + Alert.UnansweredAfter };

        sugary.Raise(new AlertSignal.Ring(low));
        await _clock.WaitForLiveAsync(Alert.UnansweredAfter);
        _clock.Advance(Alert.UnansweredAfter - TimeSpan.FromSeconds(1));
        await Eventually.Settle();
        webchat.Offered.ShouldBeEmpty();
        _clock.Advance(TimeSpan.FromSeconds(1));

        await Eventually.Until(() => webchat.Offered.Count == 1, "the offer to go out");
        webchat.Offered.ShouldHaveSingleItem().RingsFor.ShouldBe(TimeSpan.FromMinutes(27));
        await stop.CancelAsync();
    }

    // Its server could not hand it over in time.
    [Fact]
    public async Task AnAlertHandedOverWhenItIsOver_IsOfferedNowhere()
    {
        var sugary = new AlertChannel("sugary");
        var webchat = new AlertChannel("signalr");
        var (_, stop) = Run(sugary, webchat);
        var low = Low() with { EndsAt = _clock.GetUtcNow() };

        sugary.Raise(new AlertSignal.Ring(low));

        await Eventually.Until(() => sugary.Settled.Count == 1, "its origin to be told");
        webchat.Offered.ShouldBeEmpty();
        await stop.CancelAsync();
    }

    // Stopped at a satellite in time, it is nothing to anybody's phone.
    [Fact]
    public async Task AnAlarmStoppedAtASatelliteInTime_IsOfferedNowhere()
    {
        var sugary = new AlertChannel("sugary");
        var webchat = new AlertChannel("signalr");
        var voice = new AlertChannel("voice") { Household = ChannelHousehold.Own("home", home: true) };
        var (_, stop) = Run(sugary, webchat, voice);
        var low = Low() with { ChannelsFrom = _clock.GetUtcNow() + Alert.UnansweredAfter };

        sugary.Raise(new AlertSignal.Ring(low));
        await _clock.WaitForLiveAsync(Alert.UnansweredAfter);
        voice.Raise(new AlertSignal.Stop(low.AlertId));

        await Eventually.Until(() => sugary.Settled.Count == 1, "its origin to be told");
        sugary.Settled.ShouldHaveSingleItem().ShouldBe((low.AlertId, true));
        _clock.Advance(_alarmRings);
        await Eventually.Settle();
        webchat.Offered.ShouldBeEmpty();
        await stop.CancelAsync();
    }

    // It rings as long as a satellite would ring it and no longer: an alert nobody dismissed rings out, and
    // everything holding it — the timers server included — is told it stopped.
    [Fact]
    public async Task AnAlertNobodyDismisses_RingsOutWhenItsTimeIsUp()
    {
        var timers = new AlertChannel("timers");
        var webchat = new AlertChannel("signalr");
        var (_, stop) = Run(timers, webchat);
        var low = Low();

        timers.Raise(new AlertSignal.Ring(low));
        await Eventually.Until(() => webchat.Offered.Count == 1, "the offer to go out");
        await _clock.WaitForLiveAsync(_alarmRings);
        _clock.Advance(_alarmRings - TimeSpan.FromSeconds(1));
        await Eventually.Settle();
        webchat.Settled.ShouldBeEmpty();
        _clock.Advance(TimeSpan.FromSeconds(1));

        await Eventually.Until(() => webchat.Settled.Count == 1 && timers.Settled.Count == 1, "everything to be settled");
        webchat.Settled.ShouldHaveSingleItem().ShouldBe((low.AlertId, false));
        timers.Settled.ShouldHaveSingleItem().ShouldBe((low.AlertId, false));
        await Eventually.Until(() => webchat.CalledOff, "the offer to stop waiting");
        await stop.CancelAsync();
    }

    // Nothing could show it — no chat client open and no push, no Telegram linked — so nothing is
    // ringing, and the timers server is told at once rather than holding it for the window.
    [Fact]
    public async Task AnAlertNoChannelCouldShow_IsSettledAtItsOriginAtOnce()
    {
        var timers = new AlertChannel("timers");
        var webchat = new AlertChannel("signalr");
        var telegram = new AlertChannel("telegram");
        var (_, stop) = Run(timers, webchat, telegram);
        var pasta = Pasta();

        timers.Raise(new AlertSignal.Ring(pasta));
        await Eventually.Until(() => webchat.Offered.Count == 1 && telegram.Offered.Count == 1, "the offers to go out");
        webchat.NotShown();
        telegram.NotShown();

        await Eventually.Until(() => timers.Settled.Count == 1, "the timers server to be told");
        timers.Settled.ShouldHaveSingleItem().ShouldBe((pasta.AlertId, false));
        await stop.CancelAsync();
    }

    // A channel whose offer failed has not dismissed anything; the alert is still the others' to end.
    [Fact]
    public async Task AChannelWhoseOfferFails_LeavesTheAlertToTheOthers()
    {
        var timers = new AlertChannel("timers");
        var webchat = new AlertChannel("signalr") { OfferFailure = new InvalidOperationException("hub down") };
        var telegram = new AlertChannel("telegram");
        var (_, stop) = Run(timers, webchat, telegram);
        var pasta = Pasta();

        timers.Raise(new AlertSignal.Ring(pasta));
        await Eventually.Until(() => telegram.Offered.Count == 1, "the Telegram offer to go out");
        await Eventually.Settle();
        timers.Settled.ShouldBeEmpty();
        telegram.Dismiss();

        await Eventually.Until(() => timers.Settled.Count == 1, "the timers server to be told");
        timers.Settled.ShouldHaveSingleItem().ShouldBe((pasta.AlertId, true));
        await stop.CancelAsync();
    }

    // Its server is starting, or began again: the alert is put to it once it is there, for what is left of it.
    [Fact]
    public async Task AChannelNotConnectedAsAnAlertRings_IsOfferedItWhenItIs()
    {
        var sugary = new AlertChannel("sugary");
        var webchat = new AlertChannel("signalr") { Connected = false };
        var (_, stop) = Run(sugary, webchat);
        var low = Low();
        sugary.Raise(new AlertSignal.Ring(low));
        await _clock.WaitForLiveAsync(_askAgain);
        _clock.Advance(TimeSpan.FromSeconds(20));
        webchat.Offered.ShouldBeEmpty();

        webchat.Connect();

        await Eventually.Until(() => webchat.Offered.Count == 1, "the offer to go out");
        webchat.Offered.ShouldHaveSingleItem().RingsFor.ShouldBe(_alarmRings - TimeSpan.FromSeconds(20));
        webchat.Dismiss();
        await Eventually.Until(() => sugary.Settled.Count == 1, "its origin to be told");
        sugary.Settled.ShouldHaveSingleItem().ShouldBe((low.AlertId, true));
        await stop.CancelAsync();
    }

    // Connected, and it could not be taken there just now: the call broke off, or the channel could not tell where
    // its person is.
    [Fact]
    public async Task AnOfferThatFails_IsMadeAgain_UntilTheAlertIsOver()
    {
        var sugary = new AlertChannel("sugary");
        var webchat = new AlertChannel("signalr") { OfferFailure = new InvalidOperationException("the call broke off") };
        var telegram = new AlertChannel("telegram");
        var (_, stop) = Run(sugary, webchat, telegram);
        sugary.Raise(new AlertSignal.Ring(Low()));
        await Eventually.Until(() => webchat.Offered.Count == 1, "the first offer to fail");

        await _clock.AdvancePastLiveAsync(_askAgain, _askAgain);
        await Eventually.Until(() => webchat.Offered.Count == 2, "the second to be made");
        webchat.OfferFailure = null;
        await _clock.AdvancePastLiveAsync(_askAgain, _askAgain);
        await Eventually.Until(() => webchat.Offered.Count == 3, "the third to be made");
        await Eventually.Settle();
        _clock.IsLive(_askAgain).ShouldBeFalse();
        webchat.OfferFailure = new InvalidOperationException("its server went away");
        telegram.Dismiss();

        await Eventually.Until(() => sugary.Settled.Count == 1, "its origin to be told");
        webchat.Connect();
        await Eventually.Settle();
        webchat.Offered.Count.ShouldBe(3);
        await stop.CancelAsync();
    }

    // The voice server is away as its person dismisses it on their phone, and its satellites would ring on.
    [Fact]
    public async Task AChannelNotConnectedAsAnAlertEnds_IsToldWhenItIs()
    {
        var sugary = new AlertChannel("sugary");
        var voice = new AlertChannel("voice") { Household = ChannelHousehold.Own("home", home: true), Connected = false };
        var telegram = new AlertChannel("telegram");
        var (_, stop) = Run(sugary, voice, telegram);
        var low = Low();
        sugary.Raise(new AlertSignal.Ring(low));
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        telegram.Dismiss();
        await Eventually.Until(() => sugary.Settled.Count == 1, "its origin to be told");

        voice.Connect();

        await Eventually.Until(() => voice.Settled.Count == 1, "the voice server to be told");
        voice.Settled.ShouldHaveSingleItem().ShouldBe((low.AlertId, true));
        voice.Offered.ShouldBeEmpty();
        await stop.CancelAsync();
    }

    // A household's own server has no connection at all until its tunnel first opens, as after the agent began again.
    [Fact]
    public async Task AChannelTheAgentFirstHoldsAfterAnAlertEnded_IsToldOfItWhileItCouldRing()
    {
        var sugary = new AlertChannel("sugary");
        var telegram = new AlertChannel("telegram");
        var channels = new LiveConnectionSet<IAlertChannel>([sugary, telegram]);
        using var stop = new CancellationTokenSource();
        _ = new AlertRelay(channels, new RingingAlerts(_clock), NullLogger<AlertRelay>.Instance, _clock).RunAsync(stop.Token);
        var low = Low();
        sugary.Raise(new AlertSignal.Ring(low));
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        telegram.Dismiss();
        await Eventually.Until(() => sugary.Settled.Count == 1, "its origin to be told");
        var (voice, neighbours, late) = (OwnVoice("home"), OwnVoice("casa"), OwnVoice("home"));

        channels.Add(neighbours);
        channels.Add(voice);
        await Eventually.Until(() => voice.Settled.Count == 1, "the voice server to be told");
        voice.Settled.ShouldHaveSingleItem().ShouldBe((low.AlertId, true));
        _clock.Advance(_alarmRings + TimeSpan.FromMinutes(1));
        channels.Add(late);
        await Eventually.Settle();

        neighbours.Settled.ShouldBeEmpty();
        late.Settled.ShouldBeEmpty();
        await stop.CancelAsync();
    }

    private static AlertChannel OwnVoice(string household) =>
        new("voice") { Household = ChannelHousehold.Own(household, home: household == "home") };

    // Two channels that can show no alert answer at once, and an async method answering at once may hand
    // back the runtime's one cached task: the relay must tell them apart by channel, not by task, or the
    // person's open chat client is never given the chance to ring.
    [Fact]
    public async Task TwoChannelsAnsweringAtOnce_LeaveTheAlertToTheOneShowingIt()
    {
        var timers = new AlertChannel("timers");
        var webchat = new AlertChannel("signalr");
        var telegram = new AlertChannel("telegram") { ShowsNone = true };
        var voice = new AlertChannel("voice") { ShowsNone = true };
        var (_, stop) = Run(timers, webchat, telegram, voice);
        var pasta = Pasta();

        timers.Raise(new AlertSignal.Ring(pasta));
        await Eventually.Until(() => webchat.Offered.Count == 1, "the chat client's offer to go out");
        webchat.Dismiss();

        await Eventually.Until(() => timers.Settled.Count == 1, "the timers server to be told");
        timers.Settled.ShouldHaveSingleItem().ShouldBe((pasta.AlertId, true));
        await stop.CancelAsync();
    }
}

// A channel whose part the test plays: what its server raises, and what its person does with an
// offer. Records what it was offered and told.
internal sealed class AlertChannel(string channelId) : IAlertChannel
{
    public ChannelHousehold Household { get; init; } = ChannelHousehold.Every;

    private readonly System.Threading.Channels.Channel<AlertSignal> _raised =
        System.Threading.Channels.Channel.CreateUnbounded<AlertSignal>();
    private readonly TaskCompletionSource<AlertAnswer> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly List<OfferAlertParams> _offered = [];
    private readonly List<(string, bool)> _settled = [];
    private volatile bool _calledOff;

    public Exception? OfferFailure { get; set; }

    // Offers no alert tool: answered before anything is awaited.
    public bool ShowsNone { get; init; }

    // Whether its server is, as McpChannelConnection holds it.
    public bool Connected { get; set; } = true;

    public Task NextConnection => _connected.Task;

    private TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Connect()
    {
        Connected = true;
        Interlocked.Exchange(ref _connected, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
    }

    // Until when telling it waits, as a channel whose tunnel is paused does.
    public Task Settling { get; init; } = Task.CompletedTask;

    public string ChannelId => channelId;

    public IAsyncEnumerable<AlertSignal> Alerts => _raised.Reader.ReadAllAsync();

    public IReadOnlyList<OfferAlertParams> Offered => Snapshot(_offered);

    public IReadOnlyList<(string AlertId, bool Dismissed)> Settled => Snapshot(_settled);

    public bool CalledOff => _calledOff;

    public void Raise(AlertSignal signal) => _raised.Writer.TryWrite(signal);

    public void Dismiss() => _answer.TrySetResult(AlertAnswer.Dismissed);

    public void NotShown() => _answer.TrySetResult(AlertAnswer.NotDismissed);

    public async Task<AlertAnswer> OfferAlertAsync(OfferAlertParams offer, CancellationToken ct)
    {
        if (!Connected || ShowsNone)
        {
            return Connected ? AlertAnswer.NotDismissed : AlertAnswer.NotNow;
        }

        lock (_gate)
        {
            _offered.Add(offer);
        }

        if (OfferFailure is not null)
        {
            throw OfferFailure;
        }

        try
        {
            return await _answer.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _calledOff = true;
            throw;
        }
    }

    public async Task<bool> SettleAlertAsync(string alertId, bool dismissed, CancellationToken ct)
    {
        await Settling;
        if (!Connected)
        {
            return false;
        }

        lock (_gate)
        {
            _settled.Add((alertId, dismissed));
        }

        return true;
    }

    private IReadOnlyList<T> Snapshot<T>(List<T> list)
    {
        lock (_gate)
        {
            return [.. list];
        }
    }
}