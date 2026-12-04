using Domain.DTOs;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using McpChannelVoice.Settings;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// Streaming: complete sentence runs are synthesized while the agent is still writing the rest.
public partial class ReplySpeakerTests
{
    [Fact]
    public async Task SpeakUtteranceReply_TextFormingACompleteSentence_SpeaksItBeforeStreamComplete()
    {
        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());

        Say(_speaker, "Mañana por la tarde hará sol y unos veintidós grados. Por la noche ", ReplyContentType.Text, false);

        _tts.Verify(t => t.SynthesizeAsync(
            "Mañana por la tarde hará sol y unos veintidós grados.",
            It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SpeakUtteranceReply_PartialSentence_SpeaksNothingYet()
    {
        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());

        Say(_speaker, "Mañana por la tarde hará sol y unos", ReplyContentType.Text, false);

        _tts.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SpeakUtteranceReply_StreamedAnswer_SettlesTheTurnOnceAfterEverySegmentDrains()
    {
        // Settled per job, sentence one draining would end FollowUpConversation and reopen the mic.
        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());
        var turn = _session.Turn.AwaitSpoken();

        var written = new List<string>();
        var wrote = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync((chunk, _) =>
        {
            lock (written)
            { written.Add(System.Text.Encoding.UTF8.GetString(chunk.Data.Span)); }
            wrote.TrySetResult();
            return Task.CompletedTask;
        }, run.Token);

        // Segment one plays out with the agent still generating.
        Say(_speaker, "Mañana por la tarde hará sol y unos veintidós grados. ", ReplyContentType.Text, false);
        await wrote.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The claim is that a second write does not land: an absence waits out Settle.
        await Eventually.Settle();

        written.Count.ShouldBe(1);        // exactly the opening sentence has reached the satellite
        turn.IsCompleted.ShouldBeFalse();

        Say(_speaker, "Por la noche bajará bastante y habrá algo de viento del norte. ", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        // Awaited, not read: the queue signals an outcome without waiting for whoever reacts to it.
        (await turn.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
        await run.StopAsync(pump);
        written.Count.ShouldBeGreaterThan(1); // it really did stream in pieces
    }

    [Fact]
    public async Task SpeakUtteranceReply_StreamedAnswer_PublishesTurnAnchoredSpansOnlyOnce()
    {
        // Time-to-first-audio spans: N segments publish one sample, enforced by the single-use stamp.
        _session.Turn.Reset();
        Anchors.MarkTurnStart(_clock.GetTimestamp());
        Anchors.MarkSpeechEnd(_clock.GetTimestamp(), 0, _clock);
        _session.Turn.MarkDispatched(_clock.GetTimestamp());

        Say(_speaker, "Mañana por la tarde hará sol y unos veintidós grados. ", ReplyContentType.Text, false);
        Say(_speaker, "Por la noche bajará bastante y habrá algo de viento del norte. ", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);
        await _session.Turn.AwaitSpoken().WaitAsync(TimeSpan.FromSeconds(5));
        await run.StopAsync(pump);

        _published.Count(e => e.Metric == VoiceMetric.SpeechEndToFirstAudioMs).ShouldBe(1);
        _published.Count(e => e.Metric == VoiceMetric.WakeToFirstAudioMs).ShouldBe(1);
        _published.Count(e => e.Metric == VoiceMetric.AgentRoundTripMs).ShouldBe(1);
    }

    [Fact]
    public async Task SpeakUtteranceReply_StreamingDisabled_BuffersUntilStreamComplete()
    {
        var speaker = Speaker(new VoiceSettings
        {
            Tts = new TtsSettings { Streaming = new StreamingTtsConfig { Enabled = false } }
        });
        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());

        Say(speaker, "Mañana por la tarde hará sol y unos veintidós grados. ", ReplyContentType.Text, false);

        _tts.VerifyNoOtherCalls();

        Say(speaker, "", ReplyContentType.StreamComplete, true);

        _tts.Verify(t => t.SynthesizeAsync(
            It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void SpeakUtteranceReply_FirstCompleteSentenceIsShorterThanTheFirstSegmentMinimum_SpeaksNothingYet()
    {
        Say(Speaker(Streaming(firstSegmentMinChars: 40, minChars: 140)), "Claro. ",
            ReplyContentType.Text, false);

        _tts.VerifyNoOtherCalls();
    }

    [Fact]
    public void SpeakUtteranceReply_TheRunReachesTheFirstSegmentMinimum_SpeaksItWhole()
    {
        var speaker = Speaker(Streaming(firstSegmentMinChars: 40, minChars: 140));

        Say(speaker, "Claro. ", ReplyContentType.Text, false);
        Say(speaker, "En la cocina hacen veintiun grados ahora mismo. ", ReplyContentType.Text, false);

        _tts.Verify(t => t.SynthesizeAsync(
            "Claro. En la cocina hacen veintiun grados ahora mismo.",
            It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void SpeakUtteranceReply_LaterSegmentsUseTheHigherMinimum_NotTheFirstSegmentOne()
    {
        // The first run's low bar is the wait the user feels; later runs are covered by audio playing.
        var speaker = Speaker(Streaming(firstSegmentMinChars: 10, minChars: 140));

        Say(speaker, "Ya lo miro. ", ReplyContentType.Text, false);
        Say(speaker, "Hace frio. ", ReplyContentType.Text, false);

        _tts.Verify(t => t.SynthesizeAsync(
            "Ya lo miro.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        _accumulator.Flush(_conversationId).ShouldBe("Hace frio. ");
    }

    private static VoiceSettings Streaming(int firstSegmentMinChars, int minChars) => new()
    {
        Tts = new TtsSettings
        {
            Streaming = new StreamingTtsConfig
            {
                FirstSegmentMinChars = firstSegmentMinChars,
                MinChars = minChars
            }
        }
    };
}