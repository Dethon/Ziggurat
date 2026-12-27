using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Domain.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.Domain.Alerts;

// A timer or a glucose alarm rings on the household's satellites when it names some, and on its people's
// channels whenever that is not enough to be heard and understood.
public class AlertRingerTests
{
    private static readonly Account _her = new("household-home", "user-her");
    private static readonly Account _him = new("household-home", "user-him");

    private readonly AlertingVoices _voices = new();
    private readonly AlertingChannels _channels = new();

    private Task<AlertRang> RingAsync(Alert alert, CancellationToken ct = default) =>
        new AlertRinger(_voices, _channels, NullLogger<AlertRinger>.Instance).RingAsync(alert, ct);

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
    public async Task HeardAtASatellite_RingsThereAlone()
    {
        _voices.Answers(AnnouncementOutcome.Started, AnnouncementOutcome.Offline);

        (await RingAsync(Low(_bedroom))).ShouldBe(AlertRang.Satellites);

        var (household, request) = _voices.Requests.ShouldHaveSingleItem();
        household.ShouldBe(_her.TenantId);
        request.Target.ShouldBe(_bedroom);
        request.Text.ShouldBe("Glucose is low");
        request.Kind.ShouldBe(AnnounceKind.Alarm);
        request.Insistent.ShouldBe(new InsistentOptions { GapSeconds = 30 });
        _channels.Rung.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithNoTarget_RingsOnItsPeoplesChannelsAndAsksNoVoiceServer()
    {
        (await RingAsync(Low(target: null, _her, _him))).ShouldBe(AlertRang.Channels);

        _voices.Requests.ShouldBeEmpty();
        _channels.Rung.Select(alert => (alert.Owner, alert.Text, alert.Kind, alert.AgentId)).ShouldBe(
        [
            (_her, "Glucose is low", AnnounceKind.Alarm, "jonas"),
            (_him, "Glucose is low", AnnounceKind.Alarm, "jonas")
        ], ignoreOrder: true);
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

        _channels.Rung.Count.ShouldBe(2);
    }

    // Its tone sounds and says nothing of what it is about, so the channels do. Each person's alert is
    // the one the satellite knows by its id, so a dismissal in either place ends it in both.
    [Fact]
    public async Task RingingWithoutItsWords_RingsOnChannelsToo_UnderTheSameIds()
    {
        _voices.Answers(AnnouncementOutcome.Started);
        _voices.Wordless = true;

        (await RingAsync(Low(_bedroom, _her, _him))).ShouldBe(AlertRang.Both);

        var known = _voices.Requests.ShouldHaveSingleItem().Request.AlertIds;
        known.Distinct().Count().ShouldBe(2);
        known.ShouldAllBe(id => id.Length == 32);
        _channels.Rung.Select(alert => alert.AlertId).ShouldBe(known, ignoreOrder: true);
    }

    // One person's channels taking it is not the other person told.
    [Fact]
    public async Task EveryPersonIsRung_WhateverAnothersCameTo()
    {
        _channels.Takes = alert => alert.Owner == _her ? throw new InvalidOperationException("the inbox is gone") : true;

        (await RingAsync(Low(target: null, _her, _him))).ShouldBe(AlertRang.Channels);

        _channels.Rung.Count.ShouldBe(2);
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