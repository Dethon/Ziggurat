using Domain.Channels;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using global::Mcp.Hosting;
using Shouldly;

namespace Tests.Unit.Mcp.Hosting;

// Any server that holds no channel rings a person's alert the same way: into its own inbox for the
// agent, which offers it wherever the person is. What the server keeps is which of its alerts still
// ring, by household, so a stop there finds them and a settle from the agent forgets one.
public class ChannelAlertsTests
{
    private const string Agent = ChannelProtocol.ChannelClientNamePrefix + "sugary";

    private static readonly Account _her = new("0a1b", "her");
    private static readonly Account _neighbour = new("0c2d", "n1");

    private readonly ArmedClock _clock = new();
    private readonly ChannelInbox _inbox;
    private readonly ChannelAlerts _alerts;
    private long _received;

    public ChannelAlertsTests()
    {
        _inbox = new ChannelInbox(_clock);
        _alerts = new ChannelAlerts(new ChannelNotificationEmitter(_inbox, DeliveryPolicy.GateOnLive), _clock);
    }

    private ChannelAlertNotification Low(Account? person = null) => new()
    {
        AlertId = ChannelAlertNotification.NewId(),
        TenantId = (person ?? _her).TenantId,
        People = [person ?? _her],
        Text = "Glucose is low",
        Kind = AnnounceKind.Alarm,
        EndsAt = _clock.GetUtcNow() + TimeSpan.FromMinutes(30),
        ChannelsFrom = _clock.GetUtcNow() + TimeSpan.FromMinutes(3)
    };

    [Fact]
    public async Task ARing_IsRaisedForTheAgent_AsItWasAsked()
    {
        await AgentPollsAsync();
        var low = Low();

        (await _alerts.RingAsync(low, held: false, CancellationToken.None)).ShouldBeTrue();

        (await AgentPollsAsync()).ShouldHaveSingleItem().Alert.ShouldBe(low);
    }

    // Gate-on-live: an alert no agent was there to take rings nowhere, and nothing holds it as ringing.
    [Fact]
    public async Task ARingNoAgentTook_IsNotRung_ThenOrLater()
    {
        (await _alerts.RingAsync(Low(), held: false, CancellationToken.None)).ShouldBeFalse();

        (await AgentPollsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task AStop_StopsTheHouseholdsAlertsAlone_AndTellsTheAgent()
    {
        await AgentPollsAsync();
        await _alerts.RingAsync(Low(), held: false, CancellationToken.None);
        await _alerts.RingAsync(
            Low(_neighbour) with { Text = "tea timer", Kind = AnnounceKind.Timer }, held: false, CancellationToken.None);
        var hers = (await AgentPollsAsync()).Select(item => item.Alert!).Single(alert => alert.TenantId == _her.TenantId);

        (await _alerts.StopAllAsync(_her.TenantId, CancellationToken.None))
            .ShouldBe([new DismissedAlert("Glucose is low", AnnounceKind.Alarm)]);

        (await AgentPollsAsync()).ShouldHaveSingleItem().AlertStopped.ShouldNotBeNull().AlertId.ShouldBe(hers.AlertId);
        (await _alerts.StopAllAsync(_neighbour.TenantId, CancellationToken.None))
            .ShouldBe([new DismissedAlert("tea timer", AnnounceKind.Timer)]);
    }

    // The agent's word that it ended on a channel: a later stop has nothing of it to stop.
    [Fact]
    public async Task ASettledAlert_IsNoLongerStoppedHere()
    {
        await AgentPollsAsync();
        await _alerts.RingAsync(Low(), held: false, CancellationToken.None);
        var alert = (await AgentPollsAsync()).ShouldHaveSingleItem().Alert!;

        _alerts.Settle(alert.AlertId);

        (await _alerts.StopAllAsync(_her.TenantId, CancellationToken.None)).ShouldBeEmpty();
    }

    // The agent never said how it ended: it could not be told, or began again and forgot. It is over all the same.
    [Fact]
    public async Task AnAlertThatHasRungItsTime_IsNoLongerStoppedHere()
    {
        await AgentPollsAsync();
        await _alerts.RingAsync(Low(), held: false, CancellationToken.None);

        _clock.Advance(TimeSpan.FromMinutes(30));

        (await _alerts.StopAllAsync(_her.TenantId, CancellationToken.None)).ShouldBeEmpty();
    }

    // An agent keeps what it rings in memory. One that began again while an alarm rings is handed it at its first
    // poll, as it was raised; what ended meanwhile, and an agent still the same, are not.
    [Fact]
    public async Task AnAgentThatBeganAgain_IsHandedWhatStillRings()
    {
        await AgentPollsAsync("before");
        var (low, ended) = (Low(), Low());
        await _alerts.RingAsync(low, held: false, CancellationToken.None);
        await _alerts.RingAsync(ended, held: false, CancellationToken.None);
        (await AgentPollsAsync("before")).Count.ShouldBe(2);
        _alerts.Settle(ended.AlertId);
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await AgentPollsAsync("before")).ShouldBeEmpty();

        (await AgentPollsAsync("after")).ShouldHaveSingleItem().Alert.ShouldBe(low);
        _clock.Advance(TimeSpan.FromMinutes(28));
        (await AgentPollsAsync("last")).ShouldHaveSingleItem().Alert.ShouldBe(low);
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await AgentPollsAsync("too late")).ShouldBeEmpty();
    }

    // It rings at the satellites, and its people's turn comes later: an agent away as it starts is handed it when it
    // is back, the same one or another, or the first there ever was.
    [Theory]
    [InlineData("before", "before")]
    [InlineData("before", "after")]
    [InlineData(null, "first")]
    public async Task AnAlertHeldWhileNoAgentListens_IsHandedToTheNextOneThatDoes(string? before, string next)
    {
        if (before is not null)
        {
            await AgentPollsAsync(before);
            _clock.Advance(TimeSpan.FromSeconds(90));
        }

        var low = Low();
        (await _alerts.RingAsync(low, held: true, CancellationToken.None)).ShouldBeFalse();
        _clock.Advance(TimeSpan.FromSeconds(30));

        (await AgentPollsAsync(next)).ShouldHaveSingleItem().Alert.ShouldBe(low);
    }

    // Taken for an agent that was already going: the next one is handed the copy that waited, and what is raised
    // again as it comes. Whichever it goes by, the alert ends when it was to end as it was raised.
    [Fact]
    public async Task AnAlertRaisedAsTheAgentGoes_IsTheSameAlertInEveryCopyTheNextOneGets()
    {
        await AgentPollsAsync("before");
        (await _alerts.RingAsync(Low(), held: false, CancellationToken.None)).ShouldBeTrue();
        _clock.Advance(TimeSpan.FromSeconds(40));

        var copies = await AgentPollsAsync("after");

        copies.Select(item => item.Alert).Distinct().ShouldHaveSingleItem();
    }

    // As a process that names itself, and the last batch it received.
    private async Task<IReadOnlyList<ChannelInboxItem>> AgentPollsAsync(string process)
    {
        var (items, batch) = await _inbox.ReceiveAsync<(IReadOnlyList<ChannelInboxItem>, long?)>(
            Agent, TimeSpan.Zero, (items, batch) => (items, batch), CancellationToken.None, new PollerCursor(process, _received));
        _received = batch ?? _received;
        return items;
    }

    // The agent's connection polling the server: the first poll is what makes it live.
    private Task<IReadOnlyList<ChannelInboxItem>> AgentPollsAsync() =>
        _inbox.ReceiveAsync(Agent, TimeSpan.Zero, CancellationToken.None);
}