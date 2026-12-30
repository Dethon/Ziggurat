using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using McpChannelVoice.Services.Stt;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Services.WyomingProtocol;
using McpChannelVoice.Settings;

namespace McpChannelVoice.Services;

// What came of a question put aloud. Exactly one of these, always.
public abstract record SpokenAnswer
{
    // What was said, as it was transcribed. Empty when the words could not be made out.
    public sealed record Heard(string Text) : SpokenAnswer;

    // Somebody answered, and the voice was conclusively not the asker's. What they said is not handed over.
    public sealed record AnotherVoice : SpokenAnswer;

    // The question was heard, and nobody said anything.
    public sealed record Silence : SpokenAnswer;

    // Nobody can be said to have been asked: the question was not heard to the end, or nothing could be
    // heard of an answer to it.
    public sealed record Unheard : SpokenAnswer;
}

// A question the agent asks aloud mid-turn: said on a satellite, listened for, and answered with
// what came of it. What the question is about — its wording, whether to ask it again, what the
// answer means — is its caller's.
//
// It holds the session's microphone, not the session as a turn: marking a turn start or a speech
// end here would report this question's latency against the turn actually in flight (ADR 0013).
public sealed class SpokenQuestion(
    ITextToSpeech tts,
    ISpeechToText stt,
    SilenceGateFactory gates,
    VoiceSettings settings,
    TimeProvider time,
    IMetricsPublisher metrics,
    ILogger<SpokenQuestion> logger,
    CaptureListener? listener = null)
{
    // From being queued to being heard to the end, and as long again for what its turn said before it. Past
    // anything there is to say: what it bounds is a speech server that never answers.
    public static readonly TimeSpan SayWithin = TimeSpan.FromSeconds(60);

    // One question at a time on a satellite. The calls of one message are asked about at once, and a
    // question cuts in on whatever is being said, another question included.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _lines = new();

    // language is the question's own, stated rather than left to be told from its letters. asker is
    // whose answer counts; with none, whoever answers aloud answers. Being called off ends the wait
    // for the question to be heard and the open microphone alike.
    public async Task<SpokenAnswer> AskAsync(
        SatelliteSession session, string question, string language, Account? asker, CancellationToken ct)
    {
        var line = _lines.GetOrAdd(session.SatelliteId, _ => new SemaphoreSlim(1, 1));
        await line.WaitAsync(ct);
        try
        {
            return await OpenerHeardOutAsync(session, ct)
                   && CanBeAnswered(session)
                   && await SayAsync(session, question, language, ct)
                ? await ListenAsync(session, asker, ct)
                : new SpokenAnswer.Unheard();
        }
        finally
        {
            line.Release();
        }
    }

    // "Voy a abrir la puerta. ¿Apruebas unlock?": what the turn said before its question leads to it, and is
    // not cut by it. Words that failed, never came, or were cut by something else said are no reason not to ask.
    // False where an alarm rings, words before it or none: asked then, the question would cut its ring. False
    // where the satellite is gone.
    private async Task<bool> OpenerHeardOutAsync(SatelliteSession session, CancellationToken ct)
    {
        var ended = await OpenerEndedAsync(session, ct);
        var ringing = session.Playback.IsRinging;
        if (!ringing && ended is not PlaybackOutcomeKind.Discarded)
        {
            return true;
        }

        logger.LogInformation(
            "A question on {Id} was not asked: what its turn said before it ended {Outcome}, an alarm ringing: {Ringing}",
            session.SatelliteId, ended, ringing);
        return false;
    }

    // Null where nothing was said before the question, or it was still being said when the wait ran out.
    private async Task<PlaybackOutcomeKind?> OpenerEndedAsync(SatelliteSession session, CancellationToken ct)
    {
        try
        {
            return session.Playback.AnswerSoFar is { } opener ? (await opener.WaitAsync(SayWithin, time, ct)).Kind : null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    // Asked before the question is said. A satellite that went back to waiting for its wake word would say the
    // question and send no answer to it; one listening to somebody already is on a later turn than this
    // question's, and they are not talked over.
    private bool CanBeAnswered(SatelliteSession session)
    {
        if (session.Mic is { IsStreaming: true, IsOpen: false })
        {
            return true;
        }

        logger.LogInformation("A question on {Id} was not asked: the satellite is {State}",
            session.SatelliteId, session.Mic.IsStreaming ? "listening to somebody already" : "not streaming");
        return false;
    }

    // Whether it was heard to the end, which is what makes a silence after it the person's. One cut
    // short by an alarm was not, and is not said again: saying it would cut the alarm's next ring in turn.
    private async Task<bool> SayAsync(SatelliteSession session, string question, string language, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(SayWithin, time);
        var ticket = session.Playback.Enqueue(new PlaybackJob(
            Label: $"question:{session.SatelliteId}",
            Kind: PlaybackKind.Approval,
            Priority: AnnouncePriority.High,
            Audio: tts.SynthesizeAsync(
                question,
                new SynthesisOptions { Voice = session.ResolveVoice(settings), Language = language },
                deadline.Token),
            CalledOff: ct));

        // The token is this caller's own reason to stop waiting — the question called off — not a
        // guard against hanging: the queue settles every job it is handed, refused and torn down alike,
        // once its audio ends, which the deadline sees to. It ends the job as well, so which is seen first is
        // no answer: called off is called off, never a question that went unheard.
        var outcome = await ticket.Completed.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (outcome is { Kind: PlaybackOutcomeKind.Drained, ChunksWritten: > 0 })
        {
            return true;
        }

        logger.LogWarning("A question on {Id} was not heard: its playback ended {Outcome} after {Chunks} chunk(s)",
            session.SatelliteId, outcome.Kind, outcome.ChunksWritten);
        return false;
    }

    private async Task<SpokenAnswer> ListenAsync(SatelliteSession session, Account? asker, CancellationToken ct)
    {
        if (settings.FollowUp.PlaybackTailMs > 0)
        {
            // Echo guard after the question finishes, on the injected clock like FollowUpConversation's.
            await Task.Delay(TimeSpan.FromMilliseconds(settings.FollowUp.PlaybackTailMs), time, ct);
        }

        var capture = session.Mic.TryOpen(
            // The same gate the wake turn the person is answering was endpointed against, room-noise
            // cap included: a microphone that behaved differently from the one that heard them a
            // moment ago cut people off mid-answer.
            gates.Create(session.SatelliteId, session.Config),
            // An open capture like any wake turn's: Rule B must be able to ask it what it heard
            // during another satellite's wake-word span.
            new ChunkHistory(time, settings.Arbitration.HistorySpan));
        if (capture is null)
        {
            // A wake while the question was being said: the microphone is that turn's.
            return new SpokenAnswer.Unheard();
        }

        CaptureOutcome outcome;
        CaptureStats stats;
        try
        {
            outcome = await capture.Completed.WaitAsync(ct);
        }
        finally
        {
            // Called off or not. Closing pays back into the room-noise memory as one act, so a
            // satellite used mostly for confirmations still learns what its room sounds like.
            stats = session.Mic.Close(capture);
        }

        return outcome switch
        {
            // Taken by the arbiter or by a wake, which own the satellite now, or lost with it: there is no
            // one left here to ask again.
            CaptureOutcome.Abandoned or CaptureOutcome.Lost => new SpokenAnswer.Unheard(),
            CaptureOutcome.NoSpeech => new SpokenAnswer.Silence(),
            // The turn's own time ran out and its satellite was told to stop, before the person had theirs.
            CaptureOutcome.Ended when stats is { EndReason: CaptureStats.Forced, SpeechMs: 0 } => new SpokenAnswer.Unheard(),
            _ => await UnderstandAsync(session, capture, stats, asker, ct)
        };
    }

    private async Task<SpokenAnswer> UnderstandAsync(
        SatelliteSession session, UtteranceCapture capture, CaptureStats stats, Account? asker, CancellationToken ct)
    {
        try
        {
            var heard = asker is null || listener is null
                ? null
                : await listener.HearAsync(session, capture.BufferedAudio, stats, ct);
            if (heard is not null)
            {
                listener!.Report(session, stats, heard);
                if (IsAnothers(heard.Speaker, asker!))
                {
                    return new SpokenAnswer.AnotherVoice();
                }
            }

            var result = await stt.TranscribeAsync(
                heard?.Extracted?.ToAsyncEnumerable() ?? capture.Audio,
                TranscriptionOptionsFactory.Create(session.Config), ct);
            return new SpokenAnswer.Heard(result.Text ?? string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "The answer to a question on {Id} could not be written down", session.SatelliteId);
            metrics.Publish(new VoiceEvent { Metric = VoiceMetric.SttError, Error = ex.Message }.About(session));
            return new SpokenAnswer.Unheard();
        }
    }

    // Conclusively another enrolled person's, or a voice nobody enrolled. One too short to judge, or a
    // verifier with nothing to judge it by, is the asker's: they were recognised at this satellite a
    // moment ago, and a one-word answer is all a person gives.
    private static bool IsAnothers(SpeakerVerification voice, Account asker) =>
        voice.Decision == SpeakerDecision.Rejected
        || voice is { Decision: SpeakerDecision.Accepted, IdentifiedSpeaker: { } speaker } && speaker != asker.UserId;
}