using Domain.DTOs;
using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Settings;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// The playback queue under a reply: prefetched synthesis, preemption, and a queue that refuses.
public partial class ReplySpeakerTests
{
    [Fact]
    public async Task SpeakUtteranceReply_QueuedSegments_StartSynthesisWithoutWaitingForThePlaybackLoop()
    {
        // Lazy synthesis would put a TTS round trip into every sentence seam. No playback loop runs
        // here, so every recorded synthesis is one the loop did not ask for.
        var synthesized = new List<string>();
        _tts.Setup(t => t.SynthesizeAsync(
                It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns<string, SynthesisOptions, CancellationToken>((text, _, _) => Recording(text, synthesized));

        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());

        Say(_speaker, "Mañana por la tarde hará sol y unos veintidós grados. ", ReplyContentType.Text, false);
        Say(_speaker, "Por la noche bajará bastante la temperatura y habrá algo de viento del norte, así que conviene cerrar las ventanas antes de irse a dormir esta noche. ", ReplyContentType.Text, false);

        await WaitForCountAsync(synthesized, 2, TimeSpan.FromSeconds(5));
        lock (synthesized)
        { synthesized.Count.ShouldBe(2); }
    }

    [Fact]
    public async Task SpeakUtteranceReply_PrefetchDisabled_LeavesSynthesisToThePlaybackLoop()
    {
        var synthesized = new List<string>();
        _tts.Setup(t => t.SynthesizeAsync(
                It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns<string, SynthesisOptions, CancellationToken>((text, _, _) => Recording(text, synthesized));

        // No prefetch size is what the connection builds from Tts.Streaming.Prefetch switched off.
        _sessions.Register(new SatelliteSession(
            "kitchen-01", _session.Config, new PlaybackQueue(prefetchBufferChunks: null)));
        var session = _sessions.Get("kitchen-01")!;
        session.Turn.Reset();
        session.Turn.MarkDispatched(_clock.GetTimestamp());

        Say(_speaker, "Mañana por la tarde hará sol y unos veintidós grados. ", ReplyContentType.Text, false);

        await Eventually.Settle();
        lock (synthesized)
        { synthesized.ShouldBeEmpty(); }
    }

    [Fact]
    public async Task SpeakUtteranceReply_ReplySegmentPreemptedMidPlayback_SettlesTheTurnThroughTheRealPlaybackLoop()
    {
        // Only the real loop reaches the preempted outcome. Signalled from the writer, not the audio
        // source: prefetch synthesises at enqueue, before the loop owns the job to preempt.
        var playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tts.Setup(t => t.SynthesizeAsync(
                It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns<string, SynthesisOptions, CancellationToken>((_, _, _) => Gated());

        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());
        var turn = _session.Turn.AwaitSpoken();
        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(
            async (_, _) => { playing.TrySetResult(); await Task.Yield(); },
            run.Token, _clock);

        Say(_speaker, "Hola mundo", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));   // the segment is mid-drain
        _session.Playback.PreemptCurrent();

        // Silent, not Spoken: no segment drained, so no follow-up window opens over the alarm.
        (await turn.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeFalse();
        await run.StopAsync(pump);
    }

    [Fact]
    public async Task SpeakUtteranceReply_PlaybackQueueRefusesTheSegment_SettlesTheTurnAndNeverStartsTheSynthesis()
    {
        // The queue owns audio only for a job it accepted, so a refused one never synthesises.
        var pulled = 0;
        _tts.Setup(t => t.SynthesizeAsync(
                It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns<string, SynthesisOptions, CancellationToken>(
                (_, _, _) => Counting(() => Interlocked.Increment(ref pulled)));

        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());
        var turn = _session.Turn.AwaitSpoken();
        _session.Playback.CompleteAndDiscardQueued();    // the link dropped: every enqueue now refuses

        Say(_speaker, "Hola mundo", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        (await turn.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeFalse();  // nothing ever played
        Volatile.Read(ref pulled).ShouldBe(0);
    }

    private static async IAsyncEnumerable<AudioChunk> Counting(Action onPull)
    {
        onPull();
        yield return new AudioChunk { Data = new byte[16], Format = AudioFormat.WyomingStandard };
        await Task.Yield();
    }

    [Fact]
    public async Task SpeakUtteranceReply_QueuedSegmentPreemptedBeforeItStarts_ReleasesItsPrefetchedSynthesis()
    {
        // The loop cancels a preempted job before touching its audio, so no enumerator teardown
        // releases it: only an explicit dispose frees the prefetch's open TTS response.
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synthesisCalls = 0;
        _tts.Setup(t => t.SynthesizeAsync(
                It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns<string, SynthesisOptions, CancellationToken>((_, _, _) =>
                Interlocked.Increment(ref synthesisCalls) == 1 ? Gated() : DisposeTracking(disposed));

        var speaker = Speaker(new VoiceSettings
        {
            Tts = new TtsSettings
            { Streaming = new StreamingTtsConfig { FirstSegmentMinChars = 10, MinChars = 10 } }
        });

        var playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _session.Turn.Reset();
        _session.Turn.MarkDispatched(_clock.GetTimestamp());
        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(
            async (_, _) => { playing.TrySetResult(); await Task.Yield(); },
            run.Token, _clock);

        Say(speaker, "Primera frase completa. ", ReplyContentType.Text, false);
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));   // segment one is mid-drain
        Say(speaker, "Segunda frase completa. ", ReplyContentType.Text, false);       // segment two sits queued

        _session.Playback.Enqueue(new PlaybackJob(
            Label: "alarm", Kind: PlaybackKind.Alarm, Priority: AnnouncePriority.High,
            Audio: NoAudio()));

        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await run.StopAsync(pump);
    }

    [Fact]
    public async Task SpeakUtteranceReply_StreamingWithNoRoomInThePlaybackQueue_LeavesTheTextBufferedInsteadOfDroppingIt()
    {
        // TryTakeSpeakable takes text before the enqueue is accepted; a full queue must not leave a
        // hole in the answer.
        var speaker = Speaker(new VoiceSettings
        {
            Tts = new TtsSettings
            {
                Streaming = new StreamingTtsConfig { FirstSegmentMinChars = 10, MinChars = 10 }
            }
        });

        _sessions.Register(new SatelliteSession(
            "kitchen-01", _session.Config, new PlaybackQueue(replyMaxDepth: 1, announceMaxDepth: 1)));
        var session = _sessions.Get("kitchen-01")!;
        session.Turn.Reset();
        session.Turn.MarkDispatched(_clock.GetTimestamp());
        // No playback loop is running, so nothing drains and the queue stays at its cap.

        Say(speaker, "Primera frase completa. ", ReplyContentType.Text, false);
        Say(speaker, "Segunda frase completa. ", ReplyContentType.Text, false);
        Say(speaker, "Tercera frase completa. ", ReplyContentType.Text, false);

        // Whatever could not be queued is still there for StreamComplete to flush.
        var leftover = _accumulator.Flush(_conversationId);
        leftover.ShouldContain("Segunda frase completa.");
        leftover.ShouldContain("Tercera frase completa.");
    }

    [Fact]
    public void SpeakUtteranceReply_TheEnqueueIsRefusedAfterTheTextWasTaken_HandsItBackToTheBuffer()
    {
        // A completed queue is not full yet refuses, after the text left the accumulator: the
        // refusal hands it back, not a depth check asked in advance.
        var speaker = Speaker(Streaming(firstSegmentMinChars: 10, minChars: 10));
        _session.Turn.Reset();
        _session.Playback.CompleteAndDiscardQueued();

        Say(speaker, "Primera frase completa. ", ReplyContentType.Text, false);

        _accumulator.Flush(_conversationId).ShouldContain("Primera frase completa.");
    }

    // One chunk, then parks mid-drain until cancelled, which makes the preempt path reachable.
    private static async IAsyncEnumerable<AudioChunk> Gated(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        yield return new AudioChunk { Data = new byte[16], Format = AudioFormat.WyomingStandard };
        await Task.Delay(Timeout.Infinite, token);
    }

    // Parks on the prefetch's own token so DisposeAsync can unwind it.
    private static async IAsyncEnumerable<AudioChunk> DisposeTracking(TaskCompletionSource disposed,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        try
        {
            yield return new AudioChunk { Data = new byte[16], Format = AudioFormat.WyomingStandard };
            await Task.Delay(Timeout.Infinite, token);
        }
        finally
        {
            disposed.TrySetResult();
        }
    }

    // Zero chunks: drains under the frozen clock without a real-time drain wait.
    private static async IAsyncEnumerable<AudioChunk> NoAudio()
    {
        await Task.Yield();
        yield break;
    }

    private static async IAsyncEnumerable<AudioChunk> Recording(string text, List<string> sink)
    {
        lock (sink)
        { sink.Add(text); }
        await Task.Yield();
        yield return new AudioChunk
        {
            Data = System.Text.Encoding.UTF8.GetBytes(text),
            Format = AudioFormat.WyomingStandard
        };
    }

    private static async Task WaitForCountAsync(List<string> sink, int count, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (sink)
            {
                if (sink.Count >= count)
                { return; }
            }
            await Task.Delay(20);
        }
    }
}