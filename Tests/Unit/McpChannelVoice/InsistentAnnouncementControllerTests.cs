using System.Runtime.CompilerServices;
using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using Mcp.Hosting;
using McpChannelVoice.Services;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.Mcp.Hosting;

namespace Tests.Unit.McpChannelVoice;

public class InsistentAnnouncementControllerTests
{
    private sealed class CollectingPublisher : IMetricsPublisher
    {
        private readonly List<VoiceEvent> _events = [];
        public IReadOnlyList<VoiceEvent> Events
        {
            get { lock (_events) { return _events.ToList(); } }
        }
        public void Publish(MetricEvent metricEvent)
        {
            if (metricEvent is VoiceEvent v)
            {
                lock (_events)
                { _events.Add(v); }
            }
        }
    }

    private static async IAsyncEnumerable<AudioChunk> OneChunk()
    {
        yield return new AudioChunk { Data = new byte[16], Format = AudioFormat.WyomingStandard };
        await Task.CompletedTask;
    }

    private static double SecondsOf(AudioChunk chunk) =>
        (double)chunk.Data.Length / (chunk.Format.SampleRateHz * chunk.Format.SampleWidthBytes * chunk.Format.Channels);

    private sealed record Harness(
        InsistentAnnouncementController Controller,
        SatelliteSessionRegistry Sessions,
        ActiveAlertRegistry Alerts,
        CollectingPublisher Publisher,
        Mock<ITextToSpeech> Tts,
        FakeTimeProvider Time,
        Func<IReadOnlyList<string>> Stopped);

    private static Harness BuildHarness(
        FakeTimeProvider time, bool online, VoiceSettings? settings = null,
        HttpMessageHandler? http = null, params string[] satelliteIds)
    {
        var configs = satelliteIds.ToDictionary(
            id => id, id => new SatelliteConfig { Identity = "household", Room = "Kitchen" });
        var registry = new SatelliteRegistry(configs);
        var sessions = new SatelliteSessionRegistry();
        if (online)
        {
            foreach (var id in satelliteIds)
            {
                sessions.Register(new SatelliteSession(id, configs[id]));
            }
        }

        var tts = new Mock<ITextToSpeech>();
        tts.Setup(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => OneChunk());

        var alerts = new ActiveAlertRegistry();
        var publisher = new CollectingPublisher();
        var inbox = new ChannelInboxProbe("voice", DeliveryPolicy.Broadcast);
        var controller = new InsistentAnnouncementController(
            registry, sessions, tts.Object, settings ?? new VoiceSettings(), alerts, publisher, time,
            new StubHttpClientFactory(http ?? new RecordingHandler()), inbox.Emitter,
            NullLogger<InsistentAnnouncementController>.Instance);
        return new Harness(controller, sessions, alerts, publisher, tts, time, inbox.StoppedAlerts);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > timeout)
            { throw new TimeoutException("condition not met"); }
            await Task.Delay(20);
        }
    }

    // The loop ends on the token it was started with, exactly as the connection's run does. It may
    // be waiting out a job's nominal audio duration on the injected clock when the cancellation
    // arrives, and that wait is registered asynchronously after the job's last chunk — so push the
    // clock while the cancellation takes effect rather than once.
    private static async Task DrainPumpAsync(
        Task pump, FakeTimeProvider time, CancellationTokenSource run, Task? until = null)
    {
        if (until is not null)
        {
            await AdvanceUntilAsync(time, () => until.IsCompleted, TimeSpan.FromSeconds(30));
        }

        await run.CancelAsync();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!pump.IsCompleted)
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(10))
            { throw new TimeoutException("playback pump did not complete"); }
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        try
        {
            await pump;
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Pushes the fake clock forward until the condition holds, rather than once by the nominal gap.
    // Same hazard as above, on the other side of the round: both the gap delay and the previous
    // round's playback tail are registered AFTER the chunk write that moves the play counter, so a
    // single Advance can land before either timer exists — and then nothing ever moves the clock
    // again, leaving the ring loop and the pump waiting on each other until the test times out.
    private static async Task AdvanceUntilAsync(
        FakeTimeProvider time, Func<bool> condition, TimeSpan timeout, TimeSpan? step = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > timeout)
            { throw new TimeoutException("condition not met while advancing the clock"); }
            time.Advance(step ?? TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }
    }

    // Runs each online session's playback loop so enqueued jobs actually play; the writer counts
    // one invocation per round (the mock TTS yields exactly one chunk).
    private static (Task Pump, Func<int> Count, CancellationTokenSource Run) PumpPlays(
        SatelliteSession session, FakeTimeProvider time)
    {
        var count = 0;
        var run = new CancellationTokenSource();
        var pump = session.Playback.RunAsync(
            (_, _) => { Interlocked.Increment(ref count); return Task.CompletedTask; },
            run.Token, time);
        return (pump, () => Volatile.Read(ref count), run);
    }

    // Records the speaker-volume actions the controller writes to a satellite.
    private static Func<IReadOnlyList<string>> RecordVolumeActions(SatelliteSession session)
    {
        var actions = new List<string>();
        session.ControlWriter = (evt, _) =>
        {
            if (evt.Type == "speaker-volume")
            {
                lock (actions)
                { actions.Add(evt.Data["action"]!.GetValue<string>()); }
            }
            return Task.CompletedTask;
        };
        return () => { lock (actions) { return actions.ToList(); } };
    }

    // A local mute must never swallow a timer or an alarm: the hold unmutes for the ring and the
    // release puts the user's mute back. A one-round alert is the simplest shape of that — one
    // hold, one release — so the speaker is audible for the whole sequence, not part of it.
    [Fact]
    public async Task Start_InsistentAlert_BracketsTheRingWithAlertHoldAndRelease()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var session = h.Sessions.Get("kitchen-01")!;
        var actions = RecordVolumeActions(session);
        var (pump, _, run) = PumpPlays(session, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "eggs",
                Kind = AnnounceKind.Timer,
                Insistent = new() { MaxRepeats = 1 }
            },
            CancellationToken.None);

        await AdvanceUntilAsync(time, () => actions().Contains("alert-release"), TimeSpan.FromSeconds(5));
        actions().ShouldBe(["alert-hold", "alert-release"]);

        await DrainPumpAsync(pump, time, run);
    }

    // The last round is as much of the alert as the others: until it has been heard the speaker is kept
    // unmuted for it, and whoever hears it can stop it.
    [Fact]
    public async Task LastRound_KeepsTheSpeakerAndCanBeStopped_UntilItIsOver()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var session = h.Sessions.Get("kitchen-01")!;
        var actions = RecordVolumeActions(session);

        await h.Controller.StartAsync(Alarm("wake up", gapSeconds: 10, repeats: 1, "alert-1"), CancellationToken.None);
        await Eventually.Until(() => session.Playback.IsRinging, "the round to be queued");
        await Eventually.Settle();

        actions().ShouldBe(["alert-hold"]);
        h.Alerts.Acknowledge("kitchen-01").ShouldHaveSingleItem().Text.ShouldBe("wake up");
        await Eventually.Until(() => actions().Contains("alert-release"), "the speaker to be given back");
        h.Publisher.Events.ShouldContain(e => e.Metric == VoiceMetric.AlarmAcknowledged);
        h.Stopped().ShouldBe(["alert-1"]);
    }

    // A round nobody will hear any more ends the alert too: its satellite went away with it unsaid.
    [Fact]
    public async Task LastRound_OnASatelliteThatGoesAway_EndsTheAlert()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var session = h.Sessions.Get("kitchen-01")!;

        await h.Controller.StartAsync(Alarm("wake up", gapSeconds: 10, repeats: 1), CancellationToken.None);
        await Eventually.Until(() => session.Playback.IsRinging, "the round to be queued");
        session.Playback.CompleteAndDiscardQueued();
        session.Playback.DiscardUnplayed();

        // Published once the alert is out of the registry, which is the moment before.
        await Eventually.Until(
            () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmUnacknowledged), "the alert to end unacknowledged");
        h.Alerts.CountFor("kitchen-01").ShouldBe(0);
    }

    // One that is connected and takes nothing it is sent never says its round. The other has said its own, and
    // is given its speaker back.
    [Fact]
    public async Task LastRound_OnASatelliteThatTakesNothing_KeepsNoOthersSpeaker()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: ["dead-01", "kitchen-01"]);
        var actions = RecordVolumeActions(h.Sessions.Get("kitchen-01")!);
        var (pump, _, run) = PumpPlays(h.Sessions.Get("kitchen-01")!, time);
        using var gone = new CancellationTokenSource();
        _ = h.Sessions.Get("dead-01")!.Playback.RunAsync((_, _) => Task.Delay(Timeout.Infinite), gone.Token, time);

        await h.Controller.StartAsync(
            Alarm("wake up", gapSeconds: 10, repeats: 1) with { Target = new() { All = true } }, CancellationToken.None);

        await AdvanceUntilAsync(time, () => actions().Contains("alert-release"), TimeSpan.FromSeconds(10));
        actions().ShouldBe(["alert-hold", "alert-release"]);
        h.Alerts.CountFor("dead-01").ShouldBe(0);
        await gone.CancelAsync();
        await DrainPumpAsync(pump, time, run);
    }

    // Stopped at one satellite, the alert is over on all of them, and what another of them is saying by then
    // is an answer somebody there asked for.
    [Fact]
    public async Task Dismissed_AtOneSatellite_LeavesWhatAnotherIsSaying()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: ["kitchen-01", "office-01"]);
        var office = h.Sessions.Get("office-01")!.Playback;
        var (pump, plays, run) = PumpPlays(h.Sessions.Get("office-01")!, time);
        await h.Controller.StartAsync(
            Alarm("wake up", gapSeconds: 60, repeats: 10) with { Target = new() { All = true } }, CancellationToken.None);
        await Eventually.Until(() => plays() == 2, "the round to be said");
        await AdvanceUntilAsync(time, () => !office.IsRinging, TimeSpan.FromSeconds(30));
        var answer = new GatedAudio();
        var said = office.Enqueue(PlaybackFakes.Job("answer", PlaybackKind.Reply) with { Audio = answer.Play(default) });
        await answer.Started;

        h.Alerts.Acknowledge("kitchen-01").ShouldNotBeEmpty();
        await Eventually.Until(
            () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmAcknowledged), "the alert to be over");
        answer.Finish();
        await DrainPumpAsync(pump, time, run, until: said.Completed);

        (await said.Completed).Kind.ShouldBe(PlaybackOutcomeKind.Drained);
    }

    // It can be stopped between a round being queued and the satellite reaching it.
    [Fact]
    public async Task Dismissed_BeforeASatelliteReachedItsRound_IsNeverHeardThere()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var session = h.Sessions.Get("kitchen-01")!;
        await h.Controller.StartAsync(Alarm("wake up", gapSeconds: 60, repeats: 10), CancellationToken.None);
        await Eventually.Until(() => session.Playback.IsRinging, "the round to be queued");

        h.Alerts.Acknowledge("kitchen-01").ShouldNotBeEmpty();
        var (pump, plays, run) = PumpPlays(session, time);

        await Eventually.Until(() => !session.Playback.IsRinging, "the round to be let go");
        plays().ShouldBe(0);
        await DrainPumpAsync(pump, time, run);
    }

    // Nobody who left the count out, or wrote one of none, asked for an alarm that ends by itself in a few minutes.
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Start_WithNoCountToGoBy_RingsForHalfAnHour(int? repeats)
    {
        var gap = TimeSpan.FromMinutes(5);
        var time = new ArmedClock();
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var (pump, plays, run) = PumpPlays(h.Sessions.Get("kitchen-01")!, time);

        var alarm = new AnnounceRequest
        {
            Target = new() { SatelliteId = "kitchen-01" },
            Text = "wake up",
            Insistent = new() { GapSeconds = (int)gap.TotalSeconds, MaxRepeats = repeats }
        };
        await h.Controller.StartAsync(alarm, CancellationToken.None);
        // Each round heard, tone and words, and waited out as it sounds, before its gap is passed: a clock moved on
        // meanwhile left a busy machine's last round behind, given up a minute after it was due, or behind a round
        // whose sound then ended for a clock that had stopped.
        // A wait is armed in whole milliseconds.
        var sounds = TimeSpan.FromMilliseconds(
            Math.Floor(1000 * (SecondsOf(AlarmTone.Chunk(alarm.Kind)) + SecondsOf(await OneChunk().SingleAsync()))));
        const int rounds = 6;
        foreach (var round in Enumerable.Range(1, rounds))
        {
            await Eventually.Until(() => plays() == 2 * round, $"round {round} to be played");
            if (round < rounds)
            {
                await time.AdvancePastLiveAsync(sounds, sounds);
                await time.AdvancePastLiveAsync(gap, gap);
            }
        }

        await AdvanceUntilAsync(
            time, () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmUnacknowledged), TimeSpan.FromSeconds(60));

        plays().ShouldBe(2 * rounds);
        await DrainPumpAsync(pump, time, run);
    }

    // A satellite that lost its power leaves whatever is written to it unanswered for minutes. The others
    // ring meanwhile.
    [Fact]
    public async Task Start_WithASatelliteThatTakesNothing_RingsTheOthersAtOnce()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: ["dead-01", "kitchen-01"]);
        h.Sessions.Get("dead-01")!.ControlWriter = (_, _) => Task.Delay(Timeout.Infinite);

        await h.Controller.StartAsync(
            Alarm("wake up", gapSeconds: 10, repeats: 10) with { Target = new() { All = true } }, CancellationToken.None);

        await Eventually.Until(() => h.Sessions.Get("kitchen-01")!.Playback.IsRinging, "the kitchen to ring");
        h.Alerts.DismissAll();
    }

    // The release lives in the loop's finally, so it has to fire on the path that ends an alarm in
    // practice — someone dismissing it — not only on repeats running out.
    [Fact]
    public async Task Start_DismissedMidRing_StillSendsAlertRelease()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var session = h.Sessions.Get("kitchen-01")!;
        var actions = RecordVolumeActions(session);
        var (pump, _, run) = PumpPlays(session, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "wake up",
                Kind = AnnounceKind.Alarm,
                Insistent = new() { MaxRepeats = 12 }
            },
            CancellationToken.None);

        await WaitUntilAsync(() => actions().Contains("alert-hold"), TimeSpan.FromSeconds(5));
        h.Alerts.DismissAll();

        await WaitUntilAsync(() => actions().Contains("alert-release"), TimeSpan.FromSeconds(5));

        await DrainPumpAsync(pump, time, run);
    }

    // Overlapping alerts on one satellite are supported by design, so the hold is refcounted: the
    // first alert to finish must not re-mute a speaker the second one is still ringing on.
    [Fact]
    public async Task Start_OverlappingAlerts_ReleasesOnlyAfterTheLastAlertEnds()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var session = h.Sessions.Get("kitchen-01")!;
        var actions = RecordVolumeActions(session);
        var (pump, _, run) = PumpPlays(session, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "wake up",
                Kind = AnnounceKind.Alarm,
                Insistent = new() { GapSeconds = 30, MaxRepeats = 12 }
            },
            CancellationToken.None);
        await WaitUntilAsync(() => actions().Contains("alert-hold"), TimeSpan.FromSeconds(5));

        // A short timer on the same satellite, started and finished while the alarm keeps ringing.
        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "eggs",
                Kind = AnnounceKind.Timer,
                Insistent = new() { MaxRepeats = 1 }
            },
            CancellationToken.None);

        await AdvanceUntilAsync(
            time, () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmUnacknowledged),
            TimeSpan.FromSeconds(5));
        await Eventually.Settle();

        actions().ShouldNotContain("alert-release");

        h.Alerts.DismissAll();
        await WaitUntilAsync(() => actions().Contains("alert-release"), TimeSpan.FromSeconds(5));

        await DrainPumpAsync(pump, time, run);
    }

    // Speech failing costs an alert its words and nothing else: it rings its rounds beside the one
    // already ringing, and its end leaves that one's hold alone.
    [Fact]
    public async Task Start_AWordlessAlertBesideAnother_KeepsTheOthersHold()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var session = h.Sessions.Get("kitchen-01")!;
        var actions = RecordVolumeActions(session);
        var (pump, _, run) = PumpPlays(session, time);

        await h.Controller.StartAsync(Alarm("wake up", gapSeconds: 30, repeats: 12), CancellationToken.None);
        await WaitUntilAsync(() => actions().Contains("alert-hold"), TimeSpan.FromSeconds(5));

        SpeechFailsFor(h, "boom");
        await h.Controller.StartAsync(Alarm("boom", gapSeconds: 30, repeats: 1), CancellationToken.None);

        await AdvanceUntilAsync(time, () => h.Alerts.CountFor("kitchen-01") == 1, TimeSpan.FromSeconds(5));
        await Eventually.Settle();
        actions().ShouldNotContain("alert-release");

        h.Alerts.DismissAll();
        await WaitUntilAsync(() => actions().Contains("alert-release"), TimeSpan.FromSeconds(5));

        await DrainPumpAsync(pump, time, run);
    }

    private static AnnounceRequest Alarm(string text, int gapSeconds, int repeats, string? alertId = null) => new()
    {
        Target = new() { SatelliteId = "kitchen-01" },
        Text = text,
        Kind = AnnounceKind.Alarm,
        Insistent = new() { GapSeconds = gapSeconds, MaxRepeats = repeats, RampStartPercent = 100 },
        AlertId = alertId
    };

    private static void SpeechFailsFor(Harness h, string text) =>
        h.Tts.Setup(t => t.SynthesizeAsync(text, It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("tts down"));

    // Speech that never answers and never fails, which ends only when it is no longer waited for.
    private static async IAsyncEnumerable<AudioChunk> Hangs([EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        yield break;
    }

    private static readonly byte[] _tone = PcmGain.Apply(AlarmTone.Pcm(AnnounceKind.Alarm), 1).ToArray();

    // The tone is made here and needs nobody: with the speech server down an alarm still rings, every
    // round of it, and is reported as any alarm that nobody dismissed.
    [Fact]
    public async Task Start_WithSpeechDown_StillRingsItsToneEveryRound()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        SpeechFailsFor(h, "Glucose is low");
        var (pump, chunks, run) = PumpCaptures(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(Alarm("Glucose is low", gapSeconds: 10, repeats: 2), CancellationToken.None);

        await AdvanceUntilAsync(time, () => chunks().Count == 2, TimeSpan.FromSeconds(5));
        chunks().ShouldAllBe(chunk => chunk.SequenceEqual(_tone));
        await AdvanceUntilAsync(
            time, () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmUnacknowledged), TimeSpan.FromSeconds(5));
        await DrainPumpAsync(pump, time, run);
    }

    // The tone does not wait for the words: speech that takes its time, or never answers, still lets
    // the alarm be heard at once.
    [Fact]
    public async Task Start_WithSpeechThatHangs_SoundsTheToneAtOnce()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        h.Tts.Setup(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns((string _, SynthesisOptions _, CancellationToken ct) => Hangs(ct));
        var (pump, chunks, run) = PumpCaptures(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(Alarm("Glucose is low", gapSeconds: 10, repeats: 12), CancellationToken.None);

        await WaitUntilAsync(() => chunks().Count == 1, TimeSpan.FromSeconds(5));
        chunks()[0].ShouldBe(_tone);
        h.Alerts.DismissAll();
        await DrainPumpAsync(pump, time, run);
    }

    // A speech server that comes back while the alarm rings gives it its words from the next round.
    [Fact]
    public async Task Start_WithSpeechBackAfterTheFirstRound_SpeaksFromTheNext()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        h.Tts.SetupSequence(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("tts down"))
            .Returns(OneChunk());
        var (pump, chunks, run) = PumpCaptures(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(Alarm("Glucose is low", gapSeconds: 10, repeats: 3), CancellationToken.None);

        await AdvanceUntilAsync(time, () => chunks().Count == 5, TimeSpan.FromSeconds(5));
        chunks().Select(chunk => chunk.SequenceEqual(_tone)).ShouldBe([true, true, false, true, false]);
        await DrainPumpAsync(pump, time, run);
    }

    // Whoever raised it can ring its people elsewhere, so it is told when the tone is all there was.
    [Fact]
    public async Task Start_ForARaiserWithAnAlertElsewhere_SaysTheWordsNeverCame()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        SpeechFailsFor(h, "Glucose is low");

        var rung = await h.Controller.StartAsync(
            Alarm("Glucose is low", gapSeconds: 10, repeats: 12, "alert-1"), CancellationToken.None);

        rung.Wordless.ShouldBeTrue();
        rung.Satellites.ShouldHaveSingleItem().Status.ShouldBe(AnnouncementOutcome.Started);
        h.Alerts.DismissAll();
    }

    [Fact]
    public async Task Start_ForARaiserWithAnAlertElsewhere_WaitsTenSecondsForTheWordsAndNoLonger()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        h.Tts.Setup(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns((string _, SynthesisOptions _, CancellationToken ct) => Hangs(ct));

        var starting = h.Controller.StartAsync(
            Alarm("Glucose is low", gapSeconds: 60, repeats: 12, "alert-1"), CancellationToken.None);

        time.Advance(TimeSpan.FromSeconds(9));
        await Eventually.Settle();
        starting.IsCompleted.ShouldBeFalse();
        await AdvanceUntilAsync(time, () => starting.IsCompleted, TimeSpan.FromSeconds(5));
        (await starting).Wordless.ShouldBeTrue();
        h.Alerts.DismissAll();
    }

    [Fact]
    public async Task Start_WithItsWords_SaysNothingIsMissing()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");

        var rung = await h.Controller.StartAsync(
            Alarm("Glucose is low", gapSeconds: 10, repeats: 12, "alert-1"), CancellationToken.None);

        rung.Wordless.ShouldBeFalse();
        h.Alerts.DismissAll();
    }

    // Somebody at the satellite stopped it before its words were given up on: nobody is left to tell.
    [Fact]
    public async Task Start_DismissedWhileItsWordsAreAwaited_SaysNothingIsMissing()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        h.Tts.Setup(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns((string _, SynthesisOptions _, CancellationToken ct) => Hangs(ct));

        var starting = h.Controller.StartAsync(
            Alarm("Glucose is low", gapSeconds: 10, repeats: 12, "alert-1"), CancellationToken.None);
        h.Alerts.Acknowledge("kitchen-01");

        (await starting.WaitAsync(TimeSpan.FromSeconds(5))).Wordless.ShouldBeFalse();
    }

    // The same alert rings on its people's channels too, and one dismissal ends it in both places:
    // stopped at the satellite, every channel showing it is told.
    [Fact]
    public async Task Dismissed_AtASatellite_EndsItOnItsPeoplesChannels()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");

        await h.Controller.StartAsync(
            Alarm("Glucose is low", gapSeconds: 10, repeats: 12, "alert-1"), CancellationToken.None);
        h.Alerts.Acknowledge("kitchen-01");

        await WaitUntilAsync(() => h.Stopped().Count == 1, TimeSpan.FromSeconds(5));
        h.Stopped().ShouldBe(["alert-1"]);
    }

    // Dismissed on a channel, it falls silent here and nobody is told again: the agent, which said so, tells
    // the rest.
    [Fact]
    public async Task Dismissed_OnAChannel_StopsTheRingAndTellsNoChannel()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");

        await h.Controller.StartAsync(
            Alarm("Glucose is low", gapSeconds: 10, repeats: 12, "alert-1"), CancellationToken.None);
        h.Alerts.DismissedOnAChannel("alert-1");

        await WaitUntilAsync(
            () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmAcknowledged), TimeSpan.FromSeconds(5));
        h.Alerts.CountFor("kitchen-01").ShouldBe(0);
        await Eventually.Settle();
        h.Stopped().ShouldBeEmpty();
    }

    // Its rounds ran out here with nobody at the satellite: the channels ring for their own time.
    [Fact]
    public async Task RungOut_AtTheSatellites_LeavesTheChannelsRinging()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var (pump, _, run) = PumpPlays(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(
            Alarm("Glucose is low", gapSeconds: 10, repeats: 1, "alert-1"), CancellationToken.None);

        await AdvanceUntilAsync(
            time, () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmUnacknowledged), TimeSpan.FromSeconds(5));
        await Eventually.Settle();
        h.Stopped().ShouldBeEmpty();
        await DrainPumpAsync(pump, time, run);
    }

    // Home Assistant's own bridge rings here too, naming no alert and giving up on a slow answer: it
    // is answered at once, as it always was.
    [Fact]
    public async Task Start_ForARaiserWithNoAlertElsewhere_IsAnsweredAtOnce()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        h.Tts.Setup(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns((string _, SynthesisOptions _, CancellationToken ct) => Hangs(ct));

        await h.Controller.StartAsync(Alarm("Trash", gapSeconds: 10, repeats: 12), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        h.Alerts.DismissAll();
    }

    // Like PumpPlays, but records the alert flag the playback loop reports for each job — the bit
    // the Wyoming host puts on audio-start for the satellite's sink selection.
    private static (Task Pump, Func<IReadOnlyList<bool>> Flags, CancellationTokenSource Run)
        PumpRecordsAlertFlags(SatelliteSession session, FakeTimeProvider time)
    {
        var flags = new List<bool>();
        var run = new CancellationTokenSource();
        var pump = session.Playback.RunAsync(
            new PlaybackSink(
                (_, _) => Task.CompletedTask,
                OnAudioStart: (_, alert, _) =>
                {
                    lock (flags)
                    { flags.Add(alert); }
                    return Task.CompletedTask;
                }),
            run.Token,
            time);
        return (pump, () => { lock (flags) { return flags.ToList(); } }, run);
    }

    // A timer must ring on the satellite's non-attenuated alert route, not at the calibrated
    // conversational voice level — that per-satellite level is exactly what makes a kitchen
    // countdown inaudible.
    [Fact]
    public async Task Start_Timer_MarksThePlaybackJobAsAnAlert()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var (pump, flags, run) = PumpRecordsAlertFlags(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "eggs",
                Kind = AnnounceKind.Timer,
                Insistent = new() { MaxRepeats = 1 }
            },
            CancellationToken.None);

        await WaitUntilAsync(() => flags().Count >= 1, TimeSpan.FromSeconds(5));
        flags()[0].ShouldBeTrue();

        await DrainPumpAsync(pump, time, run);
    }

    [Fact]
    public async Task Start_UnknownTarget_Throws()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");

        await Should.ThrowAsync<AnnounceTargetNotFoundException>(() =>
            h.Controller.StartAsync(
                new AnnounceRequest { Target = new() { SatelliteId = "ghost" }, Text = "alarm", Insistent = new() },
                CancellationToken.None));
    }

    // A satellite that reconnects mid-alarm comes back with no hold, and one that was rebooting when
    // the loop started never got one. Re-asserting the hold on every round is what heals both.
    [Fact]
    public async Task Start_NoAck_RepeatsToCapThenUnacknowledged_SynthesizesOnce()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var session = h.Sessions.Get("kitchen-01")!;
        var actions = RecordVolumeActions(session);
        var (pump, plays, run) = PumpPlays(session, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "alarm",
                Insistent = new() { GapSeconds = 30, MaxRepeats = 3 }
            },
            CancellationToken.None);

        await WaitUntilAsync(() => plays() >= 2, TimeSpan.FromSeconds(5)); // round 1 (tone + TTS)
        actions().Count(a => a == "alert-hold").ShouldBe(1);
        await AdvanceUntilAsync(time, () => plays() >= 4, TimeSpan.FromSeconds(5)); // round 2 (tone + TTS)
        await WaitUntilAsync(
            () => actions().Count(a => a == "alert-hold") >= 2, TimeSpan.FromSeconds(5));
        await AdvanceUntilAsync(time, () => plays() >= 6, TimeSpan.FromSeconds(5)); // round 3 (== cap)

        await AdvanceUntilAsync(
            time, () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmUnacknowledged),
            TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromSeconds(60));
        await Eventually.Settle();
        plays().ShouldBe(6); // no 4th round after the cap (2 chunks per round)

        h.Tts.Verify(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()),
            Times.Once); // synthesized once, replayed across rounds

        await DrainPumpAsync(pump, time, run);
    }

    [Fact]
    public async Task Acknowledge_StopsLoopAndMarksAcknowledged()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var (pump, plays, run) = PumpPlays(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "alarm",
                Insistent = new() { GapSeconds = 30, MaxRepeats = 10 }
            },
            CancellationToken.None);

        await WaitUntilAsync(() => plays() >= 2, TimeSpan.FromSeconds(5)); // tone + TTS

        h.Alerts.Acknowledge("kitchen-01").ShouldNotBeEmpty();

        await WaitUntilAsync(
            () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmAcknowledged),
            TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromSeconds(120));
        await Eventually.Settle();
        plays().ShouldBe(2); // acknowledged before the second round (tone + TTS)

        await DrainPumpAsync(pump, time, run);
    }

    private static (Task Pump, Func<IReadOnlyList<byte[]>> Chunks, CancellationTokenSource Run) PumpCaptures(
        SatelliteSession session, FakeTimeProvider time)
    {
        var captured = new List<byte[]>();
        var run = new CancellationTokenSource();
        var pump = session.Playback.RunAsync(
            (chunk, _) => { lock (captured) { captured.Add(chunk.Data.ToArray()); } return Task.CompletedTask; },
            run.Token, time);
        return (pump, () => { lock (captured) { return captured.ToList(); } }, run);
    }

    [Fact]
    public async Task Start_AlarmRound_PlaysToneBeforeSpeech()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: true, satelliteIds: "kitchen-01");
        var (pump, chunks, run) = PumpCaptures(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "alarm",
                Insistent = new() { GapSeconds = 30, MaxRepeats = 1 }
            },
            CancellationToken.None);

        await WaitUntilAsync(() => chunks().Count >= 2, TimeSpan.FromSeconds(5)); // tone + TTS chunk
        chunks()[0].ShouldBe(PcmGain.Apply(AlarmTone.Pcm(AnnounceKind.Alarm), 0.5).ToArray());

        await DrainPumpAsync(pump, time, run);
    }

    private static VoiceSettings SettingsWithEscalation() => new()
    {
        Announce = new AnnounceSettings
        {
            Escalation = new EscalationSettings { WebhookUrl = "http://ha:8123/api/webhook/alarm-unacked" }
        }
    };

    [Fact]
    public async Task Unacknowledged_Alarm_PostsEscalationWebhook()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var http = new RecordingHandler();
        var h = BuildHarness(time, online: true, SettingsWithEscalation(), http, "kitchen-01");
        var (pump, plays, run) = PumpPlays(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "Take out the trash",
                Insistent = new() { GapSeconds = 30, MaxRepeats = 1 }
            },
            CancellationToken.None);

        await AdvanceUntilAsync(time, () => http.Requests.Count == 1, TimeSpan.FromSeconds(5));

        http.Requests[0].Uri!.ToString().ShouldBe("http://ha:8123/api/webhook/alarm-unacked");
        http.Requests[0].Body.ShouldContain("Take out the trash");
        http.Requests[0].Body.ShouldContain("kitchen-01");
        http.Requests[0].Body.ShouldContain("\"rounds\":1");

        await DrainPumpAsync(pump, time, run);
    }

    // Three minutes with nobody at a satellite is somebody to be looked for elsewhere, whatever is left of the
    // ring; and its end says nothing more.
    [Fact]
    public async Task Unanswered_ForThreeMinutes_PostsTheWebhookOnce_AndRingsOn()
    {
        var time = new ArmedClock();
        var http = new RecordingHandler();
        var h = BuildHarness(time, online: true, SettingsWithEscalation(), http, "kitchen-01");
        var (pump, _, run) = PumpPlays(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(Alarm("Take out the trash", gapSeconds: 60, repeats: 6), CancellationToken.None);
        var lastSecond = TimeSpan.FromSeconds(1);
        await time.AdvancePastLiveAsync(Alert.UnansweredAfter, by: Alert.UnansweredAfter - lastSecond);
        await Eventually.Settle();
        http.Requests.ShouldBeEmpty();

        time.Advance(lastSecond);
        await Eventually.Until(() => http.Requests.Count == 1, "the webhook to be told");
        h.Alerts.CountFor("kitchen-01").ShouldBe(1);

        // Five seconds at a time: minutes of ringing, stepped by the second, were seconds of the run.
        await AdvanceUntilAsync(
            time, () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmUnacknowledged), TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(5));
        await Eventually.Settle();
        http.Requests.Count.ShouldBe(1);
        await DrainPumpAsync(pump, time, run);
    }

    [Fact]
    public async Task Start_WakeDuringSlowEscalationWebhook_DoesNotDismissFinishedAlarm()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var http = new BlockingHandler();
        var h = BuildHarness(time, online: true, SettingsWithEscalation(), http, "kitchen-01");
        var (pump, plays, run) = PumpPlays(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "alarm",
                Insistent = new() { GapSeconds = 30, MaxRepeats = 1 }
            },
            CancellationToken.None);

        await AdvanceUntilAsync(
            time, () => http.Entered.IsCompleted, TimeSpan.FromSeconds(5)); // escalation POST started but not finished

        // The alarm loop already decided "unacknowledged" before the slow POST — its handle must be
        // out of the registry so a wake during the hung webhook can't dismiss a dead alarm.
        h.Alerts.Acknowledge("kitchen-01").ShouldBeEmpty();

        http.Release();
        await WaitUntilAsync(
            () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmUnacknowledged),
            TimeSpan.FromSeconds(5));

        await DrainPumpAsync(pump, time, run);
    }

    [Fact]
    public async Task Unacknowledged_Timer_DoesNotEscalate()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var http = new RecordingHandler();
        var h = BuildHarness(time, online: true, SettingsWithEscalation(), http, "kitchen-01");
        var (pump, plays, run) = PumpPlays(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "pasta",
                Kind = AnnounceKind.Timer,
                Insistent = new() { GapSeconds = 30, MaxRepeats = 1 }
            },
            CancellationToken.None);

        await AdvanceUntilAsync(
            time, () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmUnacknowledged),
            TimeSpan.FromSeconds(5));
        http.Requests.ShouldBeEmpty();

        await DrainPumpAsync(pump, time, run);
    }

    [Fact]
    public async Task Acknowledged_Alarm_DoesNotEscalate()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var http = new RecordingHandler();
        var h = BuildHarness(time, online: true, SettingsWithEscalation(), http, "kitchen-01");
        var (pump, plays, run) = PumpPlays(h.Sessions.Get("kitchen-01")!, time);

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "alarm",
                Insistent = new() { GapSeconds = 30, MaxRepeats = 10 }
            },
            CancellationToken.None);
        await WaitUntilAsync(() => plays() >= 1, TimeSpan.FromSeconds(5));

        h.Alerts.Acknowledge("kitchen-01").ShouldNotBeEmpty();
        await WaitUntilAsync(
            () => h.Publisher.Events.Any(e => e.Metric == VoiceMetric.AlarmAcknowledged),
            TimeSpan.FromSeconds(5));

        http.Requests.ShouldBeEmpty();

        await DrainPumpAsync(pump, time, run);
    }

    [Fact]
    public async Task Start_AllTargetsOffline_Alarm_PostsEscalationWebhook()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var http = new RecordingHandler();
        var h = BuildHarness(time, online: false, SettingsWithEscalation(), http, "kitchen-01");

        var response = await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" }, Text = "Take out the trash", Insistent = new()
            },
            CancellationToken.None);

        response.Satellites.ShouldHaveSingleItem();
        response.Satellites[0].Status.ShouldBe("offline");
        await WaitUntilAsync(() => http.Requests.Count == 1, TimeSpan.FromSeconds(5));
        http.Requests[0].Uri!.ToString().ShouldBe("http://ha:8123/api/webhook/alarm-unacked");
        http.Requests[0].Body.ShouldContain("Take out the trash");
        http.Requests[0].Body.ShouldContain("kitchen-01");
        http.Requests[0].Body.ShouldContain("\"rounds\":0");
    }

    [Fact]
    public async Task Start_AllTargetsOffline_Timer_DoesNotEscalate()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var http = new RecordingHandler();
        var h = BuildHarness(time, online: false, SettingsWithEscalation(), http, "kitchen-01");

        await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteId = "kitchen-01" },
                Text = "pasta",
                Kind = AnnounceKind.Timer,
                Insistent = new()
            },
            CancellationToken.None);

        h.Publisher.Events.ShouldContain(e => e.Metric == VoiceMetric.AlarmOffline);
        await Task.Delay(100); // give a wrongly-fired escalation a chance to surface
        http.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_MixedOfflineTargets_PublishesAlarmOfflineForOfflineSatelliteOnly()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var h = BuildHarness(time, online: false, satelliteIds: ["kitchen-01", "office-01"]);
        h.Sessions.Register(new SatelliteSession(
            "kitchen-01", new SatelliteConfig { Identity = "household", Room = "Kitchen" }));

        var response = await h.Controller.StartAsync(
            new AnnounceRequest
            {
                Target = new() { SatelliteIds = ["kitchen-01", "office-01"] },
                Text = "alarm",
                Insistent = new() { GapSeconds = 30, MaxRepeats = 10 }
            },
            CancellationToken.None);

        response.Satellites.Single(s => s.Id == "kitchen-01").Status.ShouldBe("started");
        response.Satellites.Single(s => s.Id == "office-01").Status.ShouldBe("offline");
        h.Publisher.Events.ShouldContain(e => e.Metric == VoiceMetric.AlarmOffline && e.SatelliteId == "office-01");
        h.Publisher.Events.ShouldNotContain(e => e.Metric == VoiceMetric.AlarmOffline && e.SatelliteId == "kitchen-01");

        h.Alerts.Acknowledge("kitchen-01"); // stop the ring loop
    }
}