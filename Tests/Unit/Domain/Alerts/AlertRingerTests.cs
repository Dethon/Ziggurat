using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Domain.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.Domain.Alerts;

// A timer or a glucose alarm rings on the household's satellites when it names some, and on its people's
// channels whenever that is not enough to be heard and understood.
public class AlertRingerTests
{
    private static readonly Account _her = new("household-home", "user-her");
    private static readonly Account _him = new("household-home", "user-him");

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly AlertingVoices _voices = new();
    private readonly AlertingChannels _channels = new();

    private Task<AlertRang> RingAsync(Alert alert, CancellationToken ct = default) =>
        new AlertRinger(_voices, _channels, _clock, NullLogger<AlertRinger>.Instance).RingAsync(alert, ct);

    private static Alert Low(AnnounceTarget? target, params Account[] people) => new()
    {
        TenantId = _her.TenantId,
        Target = target,
        People = people.Length == 0 ? [_her] : people,
        Text = "Glucose is low",
        Kind = AnnounceKind.Alarm,
        Insistent = new InsistentOptions { GapSeconds = 30 },
        AgentId = "jonas"
    };

    private static readonly AnnounceTarget _bedroom = new() { Room = "Bedroom" };

    [Fact]
    public async Task HeardAtASatellite_RingsThere_AsItWasRaised()
    {
        _voices.Answers(AnnouncementOutcome.Started, AnnouncementOutcome.Offline);

        (await RingAsync(Low(_bedroom))).ShouldBe(AlertRang.Satellites);

        var (household, request) = _voices.Requests.ShouldHaveSingleItem();
        household.ShouldBe(_her.TenantId);
        request.Target.ShouldBe(_bedroom);
        request.Text.ShouldBe("Glucose is low");
        request.Kind.ShouldBe(AnnounceKind.Alarm);
        request.Insistent.ShouldBe(new InsistentOptions { GapSeconds = 30 });
    }

    // Nobody may be there to stop it: its people's channels ring too after three minutes, for what is left of
    // it, unless a satellite's stop reaches the agent first, by the id both know it by.
    [Fact]
    public async Task HeardAtASatellite_IsRaisedForItsPeoplesChannels_ThreeMinutesLater()
    {
        (await RingAsync(Low(_bedroom, _her, _him))).ShouldBe(AlertRang.Satellites);

        var raised = _channels.Rung.ShouldHaveSingleItem();
        raised.ChannelsFrom.ShouldBe(_clock.GetUtcNow() + TimeSpan.FromMinutes(3));
        raised.EndsAt.ShouldBe(_clock.GetUtcNow() + TimeSpan.FromMinutes(30));
        raised.People.ShouldBe([_her, _him]);
        raised.AlertId.ShouldBe(_voices.Requests.ShouldHaveSingleItem().Request.AlertId);
        _channels.Held.ShouldBeTrue();
    }

    // A timer, or an alarm written with a short count, has rung out by then.
    [Fact]
    public async Task HeardAtASatellite_AndOverWithinThreeMinutes_IsRaisedForNoChannel()
    {
        (await RingAsync(Low(_bedroom) with { Insistent = Alert.TimerRing })).ShouldBe(AlertRang.Satellites);
        (await RingAsync(Low(_bedroom) with { Insistent = new() { GapSeconds = 30, MaxRepeats = 6 } })).ShouldBe(AlertRang.Satellites);

        _channels.Rung.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithNoTarget_RingsOnItsPeoplesChannelsAtOnceAndAsksNoVoiceServer()
    {
        (await RingAsync(Low(target: null, _her, _him))).ShouldBe(AlertRang.Channels);

        _voices.Requests.ShouldBeEmpty();
        var raised = _channels.Rung.ShouldHaveSingleItem();
        (raised.TenantId, raised.Text, raised.Kind, raised.AgentId)
            .ShouldBe((_her.TenantId, "Glucose is low", AnnounceKind.Alarm, "jonas"));
        raised.People.ShouldBe([_her, _him]);
        _channels.Held.ShouldBeFalse();
        raised.ChannelsFrom.ShouldBe(_clock.GetUtcNow());
        raised.EndsAt.ShouldBe(_clock.GetUtcNow() + TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task WithEverySatelliteOffline_RingsOnChannels()
    {
        _voices.Answers(AnnouncementOutcome.Offline, AnnouncementOutcome.Offline);

        (await RingAsync(Low(_bedroom))).ShouldBe(AlertRang.Channels);
    }

    public static TheoryData<Exception> NothingHeard => new()
    {
        new VoiceHubUnavailableException("The voice hub is unreachable: its tunnel is not open"),
        // The room or satellite it names is gone: renamed since the alert was set.
        new VoiceHubRejectedException(404, "The voice hub answered 404 (Not Found)."),
        new VoiceHubRejectedException(500, "The voice hub answered 500."),
        // A request timeout no one cancelled.
        new TaskCanceledException("request timed out"),
        new InvalidOperationException("no such room")
    };

    // Whatever kept the satellites from ringing, its people are told where they are.
    [Theory]
    [MemberData(nameof(NothingHeard))]
    public async Task WithNoSatelliteKnownToRing_RingsOnChannels(Exception thrown)
    {
        _voices.Throw = thrown;

        (await RingAsync(Low(_bedroom, _her, _him))).ShouldBe(AlertRang.Channels);

        var raised = _channels.Rung.ShouldHaveSingleItem();
        raised.People.ShouldBe([_her, _him]);
        raised.ChannelsFrom.ShouldBe(_clock.GetUtcNow());
    }

    // Its tone sounds and says nothing of what it is about, so the channels do, at once. It is the one the
    // satellite knows by its id, so a dismissal in either place ends it in both.
    [Fact]
    public async Task RingingWithoutItsWords_RingsOnChannelsToo_UnderTheSameId()
    {
        _voices.Answers(AnnouncementOutcome.Started);
        _voices.Wordless = true;

        (await RingAsync(Low(_bedroom, _her, _him))).ShouldBe(AlertRang.Both);

        var known = _voices.Requests.ShouldHaveSingleItem().Request.AlertId.ShouldNotBeNull();
        known.Length.ShouldBe(32);
        var raised = _channels.Rung.ShouldHaveSingleItem();
        raised.AlertId.ShouldBe(known);
        _channels.Held.ShouldBeTrue();
        raised.ChannelsFrom.ShouldBe(_clock.GetUtcNow());
    }

    [Fact]
    public async Task WithNoAgentListening_RangNowhere()
    {
        _channels.Takes = _ => false;

        (await RingAsync(Low(target: null))).ShouldBe(AlertRang.Nowhere);
    }

    [Fact]
    public async Task WithChannelsFailing_RangNowhereAndThrowsNothing()
    {
        _voices.Throw = new VoiceHubUnavailableException("The voice hub is unreachable");
        _channels.Takes = _ => throw new InvalidOperationException("the inbox is gone");

        (await RingAsync(Low(_bedroom))).ShouldBe(AlertRang.Nowhere);
    }

    [Fact]
    public async Task Cancelled_IsTheAbortItIs()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _voices.Throw = new OperationCanceledException(cancelled.Token);

        await Should.ThrowAsync<OperationCanceledException>(() => RingAsync(Low(_bedroom), cancelled.Token));
        _channels.Rung.ShouldBeEmpty();
    }
}