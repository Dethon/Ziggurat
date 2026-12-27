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

    private static ChannelAlertNotification Low(Account? person = null) => new()
    {
        AlertId = ChannelAlertNotification.NewId(),
        TenantId = (person ?? _her).TenantId,
        People = [person ?? _her],
        Text = "Glucose is low",
        Kind = AnnounceKind.Alarm,
        RingsFor = TimeSpan.FromMinutes(30),
        ChannelsAfter = TimeSpan.FromMinutes(3)
    };

    [Fact]
    public async Task ARing_IsRaisedForTheAgent_AsItWasAsked()
    {
        await AgentPollsAsync();
        var low = Low();

        (await _alerts.RingAsync(low, CancellationToken.None)).ShouldBeTrue();

        (await AgentPollsAsync()).ShouldHaveSingleItem().Alert.ShouldBe(low);
    }

    // Gate-on-live: an alert no agent was there to take rings nowhere, and nothing holds it as ringing.
    [Fact]
    public async Task ARingNoAgentTook_IsNotRung_AndNothingIsLeftToStop()
    {
        (await _alerts.RingAsync(Low(), CancellationToken.None)).ShouldBeFalse();

        (await _alerts.StopAllAsync(_her.TenantId, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AStop_StopsTheHouseholdsAlertsAlone_AndTellsTheAgent()
    {
        await AgentPollsAsync();
        await _alerts.RingAsync(Low(), CancellationToken.None);
        await _alerts.RingAsync(
            Low(_neighbour) with { Text = "tea timer", Kind = AnnounceKind.Timer }, CancellationToken.None);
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
        await _alerts.RingAsync(Low(), CancellationToken.None);
        var alert = (await AgentPollsAsync()).ShouldHaveSingleItem().Alert!;

        _alerts.Settle(alert.AlertId);

        (await _alerts.StopAllAsync(_her.TenantId, CancellationToken.None)).ShouldBeEmpty();
    }

    // The agent never said how it ended: it could not be told, or began again and forgot. It is over all the same.
    [Fact]
    public async Task AnAlertThatHasRungItsTime_IsNoLongerStoppedHere()
    {
        await AgentPollsAsync();
        await _alerts.RingAsync(Low(), CancellationToken.None);

        _clock.Advance(TimeSpan.FromMinutes(30));

        (await _alerts.StopAllAsync(_her.TenantId, CancellationToken.None)).ShouldBeEmpty();
    }

    // An agent keeps what it rings in memory. One that began again while an alarm rings is handed it at its first
    // poll, for what is left of it; what ended meanwhile, and an agent still the same, are not.
    [Fact]
    public async Task AnAgentThatBeganAgain_IsHandedWhatStillRings_ForWhatIsLeftOfIt()
    {
        await AgentPollsAsync("before");
        var (low, ended) = (Low(), Low());
        await _alerts.RingAsync(low, CancellationToken.None);
        await _alerts.RingAsync(ended, CancellationToken.None);
        (await AgentPollsAsync("before")).Count.ShouldBe(2);
        _alerts.Settle(ended.AlertId);
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await AgentPollsAsync("before")).ShouldBeEmpty();

        var again = (await AgentPollsAsync("after")).ShouldHaveSingleItem().Alert;

        again.ShouldBe(low with { RingsFor = TimeSpan.FromMinutes(29), ChannelsAfter = TimeSpan.FromMinutes(2) });
        _clock.Advance(TimeSpan.FromMinutes(4));
        (await AgentPollsAsync("last")).ShouldHaveSingleItem().Alert
            .ShouldBe(low with { RingsFor = TimeSpan.FromMinutes(25), ChannelsAfter = TimeSpan.Zero });
        _clock.Advance(TimeSpan.FromMinutes(25));
        (await AgentPollsAsync("too late")).ShouldBeEmpty();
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