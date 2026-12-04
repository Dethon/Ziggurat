using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using McpChannelVoice.Settings;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// Latency spans: the round trip at the stream's end, the rest at first audio; a span is anchored to a
// turn only by the single-use dispatch stamp.
public partial class ReplySpeakerTests
{
    [Fact]
    public async Task SpeakUtteranceReply_StreamComplete_PublishesTtsLatencyFromPlaybackNotEnqueue()
    {
        // One clock throughout, or the queue-wait span is computed across two timelines.
        Anchors.MarkTurnStart(_clock.GetTimestamp());
        _session.Turn.MarkDispatched(_clock.GetTimestamp()); // turn-anchored spans need the dispatch proof
        _clock.Advance(TimeSpan.FromMilliseconds(1000)); // STT + agent thinking before the reply arrives

        Say(_speaker, "hola mundo", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        // Enqueued but not yet played, so no TTS latency exists yet.
        _published.ShouldNotContain(e => e.Metric == VoiceMetric.TtsLatencyMs);

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token, _clock);

        // No clock advance needed: this audio has no nominal duration, so the loop never parks on a
        // real-time tail.
        await _session.Turn.AwaitSpoken().WaitAsync(TimeSpan.FromSeconds(5));
        await run.StopAsync(pump);

        _published.Count(e => e.Metric == VoiceMetric.TtsLatencyMs).ShouldBe(1);
        var wake = _published.SingleOrDefault(e => e.Metric == VoiceMetric.WakeToFirstAudioMs);
        wake.ShouldNotBeNull();
        wake.DurationMs.ShouldBe(1000); // turn-start -> first audio (synthesis was instant in fake time)
    }

    [Fact]
    public async Task SpeakUtteranceReply_AScheduleFiringIntoALiveSession_PublishesNoTurnAnchoredSpans()
    {
        // "Recuérdame en dos minutos" fires into a live session (the mapping lives 5 minutes), so it
        // comes down the utterance path. Against the earlier turn's anchors it would publish
        // SpeechEndToFirstAudioMs ≈ 120000, wrecking Avg/P95/Max on the headline metric.
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");
        Anchors.MarkTurnStart(_clock.GetTimestamp());
        Anchors.MarkSpeechEnd(_clock.GetTimestamp(), endpointTailMs: 0, _clock);
        _clock.Advance(TimeSpan.FromMinutes(2));

        SayFor("sched-turn", "son las diez", ReplyContentType.Text, false, agentInitiated: true);
        SayFor("sched-turn", "", ReplyContentType.StreamComplete, true, agentInitiated: true);

        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(
            async (_, _) => { heard.TrySetResult(); await Task.Yield(); }, run.Token, _clock);
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await run.StopAsync(pump);

        _published.ShouldNotContain(e => e.Metric == VoiceMetric.SpeechEndToFirstAudioMs);
        _published.ShouldNotContain(e => e.Metric == VoiceMetric.WakeToFirstAudioMs);
    }

    [Fact]
    public async Task SpeakUtteranceReply_StreamCompleteAfterDispatch_PublishesAgentRoundTrip()
    {
        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromSeconds(4)); // the agent thinking

        Say(_speaker, "listo", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        var roundTrip = _published.SingleOrDefault(e => e.Metric == VoiceMetric.AgentRoundTripMs);
        roundTrip.ShouldNotBeNull();
        roundTrip!.DurationMs.ShouldBe(4000);
    }

    [Fact]
    public async Task SpeakUtteranceReply_StreamCompleteWithoutDispatch_PublishesNoAgentRoundTrip()
    {
        // An announce or scheduled delivery was never dispatched, so it has no round trip.
        _session.Turn.Reset();

        Say(_speaker, "listo", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        _published.ShouldNotContain(e => e.Metric == VoiceMetric.AgentRoundTripMs);
    }

    [Fact]
    public async Task SpeakUtteranceReply_PreambleBeforeDispatchedAnswer_DoesNotConsumeTheStampForTheAnswer()
    {
        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromSeconds(2));

        Say(_speaker, "Buscando.", ReplyContentType.Text, false);
        Preamble(_speaker);
        Say(_speaker, "Veintiún grados.", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        var roundTrip = _published.SingleOrDefault(e => e.Metric == VoiceMetric.AgentRoundTripMs);
        roundTrip.ShouldNotBeNull();
        roundTrip!.DurationMs.ShouldBe(2000);
    }

    [Fact]
    public async Task SpeakUtteranceReply_TwoDispatchedTurnsInSequence_PublishesAgentRoundTripBothTimes()
    {
        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromSeconds(2));
        Say(_speaker, "primero", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromSeconds(3));
        Say(_speaker, "segundo", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        var roundTrips = _published.Where(e => e.Metric == VoiceMetric.AgentRoundTripMs).ToList();
        roundTrips.Count.ShouldBe(2);
        roundTrips[0].DurationMs.ShouldBe(2000);
        roundTrips[1].DurationMs.ShouldBe(3000);
    }

    [Fact]
    public async Task SpeakUtteranceReply_AgentRoundTripPublishCost_LandsInTheQueueWaitRatherThanNoSpan()
    {
        // EnqueuedAt is taken before the round-trip publish so the spans are adjacent; a publisher
        // that costs fake time models that publish's cost.
        const int publishMs = 50;
        var metrics = new Mock<IMetricsPublisher>();
        metrics.Setup(m => m.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e =>
            {
                if (e is VoiceEvent v)
                {
                    lock (_published)
                    { _published.Add(v); }
                }
                _clock.Advance(TimeSpan.FromMilliseconds(publishMs));
            });

        var speaker = Speaker(new VoiceSettings(), metrics.Object);

        // All three anchors coincide, so the three sub-spans must tile SpeechEndToFirstAudioMs exactly.
        _session.Turn.Reset();
        // Keyed: the missing-key fallback would publish an error whose cost lands inside the spans.
        _session.Turn.StampTurnKey("turn-1");
        Anchors.MarkTurnStart(_clock.GetTimestamp());
        Anchors.MarkSpeechEnd(_clock.GetTimestamp(), endpointTailMs: 0, _clock);
        _session.Turn.MarkDispatched(_clock.GetTimestamp());
        _clock.Advance(TimeSpan.FromSeconds(2)); // the agent thinking

        Say(speaker, "listo", ReplyContentType.Text, false);
        Say(speaker, "", ReplyContentType.StreamComplete, true);

        _clock.Advance(TimeSpan.FromMilliseconds(400)); // the reply waits behind another job

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token, _clock);
        await _session.Turn.AwaitSpoken().WaitAsync(TimeSpan.FromSeconds(5));
        await run.StopAsync(pump);

        var roundTrip = _published.Single(e => e.Metric == VoiceMetric.AgentRoundTripMs).DurationMs;
        var queueWait = _published.Single(e => e.Metric == VoiceMetric.ReplyQueueWaitMs).DurationMs;
        var tts = _published.Single(e => e.Metric == VoiceMetric.TtsLatencyMs).DurationMs;
        var whole = _published.Single(e => e.Metric == VoiceMetric.SpeechEndToFirstAudioMs).DurationMs;

        roundTrip.ShouldBe(2000);
        queueWait.ShouldBe(400 + publishMs); // the publish's own cost is inside the queue wait
        (roundTrip + queueWait + tts).ShouldBe(whole);
    }

    [Fact]
    public async Task SpeakUtteranceReply_TurnEndsWithNoAudio_DoesNotLeaveTheDispatchStampForALaterReply()
    {
        // A tool-only turn never consumes the stamp in SpeakAsync; left behind, a later schedule
        // firing into the session would publish spans anchored to this turn.
        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());

        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        _session.Turn.TryConsumeDispatchedAt().ShouldBeNull();
    }

    [Fact]
    public async Task SpeakUtteranceReply_AKeylessScheduleFiringIntoALiveSession_PublishesNoTurnAnchoredSpans()
    {
        // The same fire from an agent that predates the turn key (send_reply's optional parameters
        // exist for that skew): Classify takes it as the turn in flight, so only the already-consumed
        // dispatch stamp keeps it off the spans.
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");
        Anchors.MarkTurnStart(_clock.GetTimestamp());
        Anchors.MarkSpeechEnd(_clock.GetTimestamp(), endpointTailMs: 0, _clock);
        _clock.Advance(TimeSpan.FromMinutes(2));

        SayFor(null, "son las diez", ReplyContentType.Text, false);
        SayFor(null, "", ReplyContentType.StreamComplete, true);

        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(
            async (_, _) => { heard.TrySetResult(); await Task.Yield(); }, run.Token, _clock);
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await run.StopAsync(pump);

        _published.ShouldNotContain(e => e.Metric == VoiceMetric.SpeechEndToFirstAudioMs);
        _published.ShouldNotContain(e => e.Metric == VoiceMetric.WakeToFirstAudioMs);
    }
}