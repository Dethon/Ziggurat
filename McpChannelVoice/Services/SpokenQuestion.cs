using Domain.Contracts;
using Domain.DTOs.Channel;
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
    ILogger<SpokenQuestion> logger,
    ISpeakerVerifier? voices = null)
{
    // language is the question's own, stated rather than left to be told from its letters. asker is
    // whose answer counts; with none, whoever answers aloud answers. Being called off ends the wait
    // for the question to be heard and the open microphone alike.
    public async Task<SpokenAnswer> AskAsync(
        SatelliteSession session, string question, string language, Account? asker, CancellationToken ct)
    {
        // The satellite went back to waiting for its wake word: it would say the question, and send no
        // answer to it.
        if (!session.Mic.IsStreaming)
        {
            logger.LogInformation("A question on {Id} was not asked: the satellite is not streaming", session.SatelliteId);
            return new SpokenAnswer.Unheard();
        }

        if (!await SayAsync(session, question, language, ct))
        {
            return new SpokenAnswer.Unheard();
        }

        return await ListenAsync(session, asker, ct);
    }

    // Whether it was heard to the end, which is what makes a silence after it the person's. One cut
    // short by an alarm or an alert being dismissed was not, and is not said again: saying it would cut
    // the alarm's next ring in turn.
    private async Task<bool> SayAsync(SatelliteSession session, string question, string language, CancellationToken ct)
    {
        var ticket = session.Playback.Enqueue(new PlaybackJob(
            Label: $"question:{session.SatelliteId}",
            Kind: PlaybackKind.Approval,
            Priority: AnnouncePriority.High,
            Audio: tts.SynthesizeAsync(
                question, new SynthesisOptions { Voice = session.ResolveVoice(settings), Language = language }, default)));

        // The token is this caller's own reason to stop waiting — the question called off — not a
        // guard against hanging: the queue settles every job it is handed, refused and torn down alike.
        var outcome = await ticket.Completed.WaitAsync(ct);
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

        var capture = session.Mic.Open(
            // The same gate the wake turn the person is answering was endpointed against, room-noise
            // cap included: a microphone that behaved differently from the one that heard them a
            // moment ago cut people off mid-answer.
            gates.Create(session.SatelliteId, session.Config),
            // An open capture like any wake turn's: Rule B must be able to ask it what it heard
            // during another satellite's wake-word span.
            new ChunkHistory(time, settings.Arbitration.HistorySpan));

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
            // The arbiter gave the turn to another satellite and already re-armed this one, so there
            // is no one left here to ask again.
            CaptureOutcome.Abandoned => new SpokenAnswer.Unheard(),
            CaptureOutcome.NoSpeech => new SpokenAnswer.Silence(),
            _ => await UnderstandAsync(session, capture, stats, asker, ct)
        };
    }

    private async Task<SpokenAnswer> UnderstandAsync(
        SatelliteSession session, UtteranceCapture capture, CaptureStats stats, Account? asker, CancellationToken ct)
    {
        SpeakerVerification? voice = asker is null || voices is null
            ? null
            : await voices.VerifyAsync(capture.BufferedAudio, stats.SpeechMs, session.Config, ct);
        if (asker is not null && voice is { } heard && IsAnothers(heard, asker))
        {
            return new SpokenAnswer.AnotherVoice();
        }

        var options = TranscriptionOptionsFactory.Create(session.SatelliteId, session.Config, voice, stats);
        var result = await stt.TranscribeAsync(capture.Audio, options, ct);
        return new SpokenAnswer.Heard(result.Text ?? string.Empty);
    }

    // Conclusively another enrolled person's, or a voice nobody enrolled. One too short to judge, or a
    // verifier with nothing to judge it by, is the asker's: they were recognised at this satellite a
    // moment ago, and a one-word answer is all a person gives.
    private static bool IsAnothers(SpeakerVerification voice, Account asker) =>
        voice.Decision == SpeakerDecision.Rejected
        || voice is { Decision: SpeakerDecision.Accepted, IdentifiedSpeaker: { } speaker } && speaker != asker.UserId;
}