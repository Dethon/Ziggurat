using System.Text.Json.Nodes;
using Domain.Alerts;
using Domain.DTOs.Channel;
using Domain.DTOs.Sugary;
using Domain.DTOs.Voice;
using Domain.Exceptions;
using Domain.Tools.Sugary.Watches;
using McpServerSugary.Glucose;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.Domain.Alerts;

namespace Tests.Unit.McpServerSugary;

// The alert a glucose watch's alarm is: what it says and how, on which satellites, and whose channels
// it may ring on. Where it comes to be heard is AlertRinger's, and tested there.
public class GlucoseAnnounceTests
{
    private static readonly Account _her = new("household-home", "user-her");
    private const string Writer = "user-him";

    private readonly AlertingVoices _voices = new();
    private readonly AlertingChannels _channels = new();

    private GlucoseAnnounce Announce() => new(
        new AlertRinger(_voices, _channels, NullLogger<AlertRinger>.Instance), NullLogger<GlucoseAnnounce>.Instance);

    [Fact]
    public async Task ATarget_RingsAnAlarmOnTheSubjectsHouseholdsSatellites()
    {
        var rang = await Announce().RingAsync(
            Fired(writer: Writer), Effect("""{"room": "Bedroom"}"""), Report(), CancellationToken.None);

        rang.ShouldBeTrue();
        var (household, request) = _voices.Requests.ShouldHaveSingleItem();
        household.ShouldBe(_her.TenantId);
        request.Target.Room.ShouldBe("Bedroom");
        request.Text.ShouldBe("Glucose is low");
        request.Kind.ShouldBe(AnnounceKind.Alarm);
        _channels.Rung.ShouldBeEmpty();
    }

    // Left out, it rings as a timer does: at once, at full volume, until somebody stops it — never a
    // one-shot announcement nothing could dismiss. One that does not read is left out too, rather than
    // the alarm not ringing.
    [Theory]
    [InlineData(null)]
    [InlineData("""{"gapSeconds": "often"}""")]
    public async Task NoInsistentOptionsToRead_RingsInsistentlyAsATimerDoes(string? insistent)
    {
        await Announce().RingAsync(Fired(), Effect("""{"all": true}""", insistent), Report(), CancellationToken.None);

        _voices.Requests.ShouldHaveSingleItem().Request.Insistent
            .ShouldBe(new InsistentOptions { GapSeconds = 10, MaxRepeats = 12, RampStartPercent = 100 });
    }

    // Given, its fields are hers and what it leaves out is the voice server's alarm default, as a home
    // watch's announcement reads it.
    [Fact]
    public async Task InsistentOptions_AreTheWatchsOwn()
    {
        await Announce().RingAsync(
            Fired(), Effect("""{"all": true}""", """{"gapSeconds": 30, "maxDurationSeconds": 600}"""), Report(),
            CancellationToken.None);

        _voices.Requests.ShouldHaveSingleItem().Request.Insistent
            .ShouldBe(new InsistentOptions { GapSeconds = 30, MaxDurationSeconds = 600 });
    }

    [Fact]
    public async Task NoTarget_RingsOnTheSubjectsChannelsAndAsksNoVoiceServer()
    {
        var rang = await Announce().RingAsync(Fired(), Effect(target: null), Report(), CancellationToken.None);

        rang.ShouldBeTrue();
        _voices.Requests.ShouldBeEmpty();
        var rung = _channels.Rung.ShouldHaveSingleItem();
        (rung.Owner, rung.Text, rung.Kind, rung.AgentId).ShouldBe((_her, "Glucose is low", AnnounceKind.Alarm, "jonas"));
    }

    // The room it names was renamed since the watch was written: a medical alarm never goes silent over it.
    [Fact]
    public async Task ATargetNoLongerThere_RingsOnTheSubjectsAndTheWritersChannels()
    {
        _voices.Throw = new VoiceHubRejectedException(404, "The voice hub answered 404 (Not Found).");

        (await Announce().RingAsync(Fired(writer: Writer), Effect("""{"room": "Attic"}"""), Report(), CancellationToken.None))
            .ShouldBeTrue();

        _channels.Rung.Select(alert => alert.Owner.UserId).ShouldBe([_her.UserId, Writer], ignoreOrder: true);
    }

    [Fact]
    public async Task NoAgentTakingAnyAlert_RangNothing()
    {
        _channels.Takes = _ => false;

        (await Announce().RingAsync(Fired(writer: Writer), Effect(target: null), Report(), CancellationToken.None))
            .ShouldBeFalse();
    }

    private static GlucoseAnnounceEffect Effect(string? target, string? insistent = null) => new(
        "Glucose is low",
        target is null ? null : JsonNode.Parse(target)!.AsObject(),
        insistent is null ? null : JsonNode.Parse(insistent)!.AsObject());

    private static FiredGlucoseWatch Fired(string? writer = null)
    {
        var trigger = new GlucoseLevelTrigger(GlucoseBound.Below, 70);
        var spec = new GlucoseWatchSpec
        {
            Name = "low",
            Triggers = [trigger],
            Effects = [new GlucoseAnnounceEffect("Glucose is low", null, null)]
        };
        return new FiredGlucoseWatch(_her, new StoredGlucoseWatch
        {
            Id = "low",
            SubjectUserId = _her.UserId,
            WriterUserId = writer ?? _her.UserId,
            AgentId = "jonas",
            Spec = spec.ToJson()
        }, spec);
    }

    private static GlucoseTriggerFire Report() => new(
        0, new GlucoseLevelTrigger(GlucoseBound.Below, 70), DateTimeOffset.Parse("2026-11-18T03:10:00Z"),
        new SensorReading(DateTimeOffset.Parse("2026-11-18T03:10:00Z"), 62, GlucoseTrend.Falling),
        null, null, DateTimeOffset.Parse("2026-11-18T03:10:00Z"), null);
}