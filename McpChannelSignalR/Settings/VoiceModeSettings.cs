using Infrastructure.Clients.Speech;
using Infrastructure.Voice.Endpointing;

namespace McpChannelSignalR.Settings;

// WebChat's voice mode: a satellite's turn-taking for the conversation open in a browser. The hub
// listens (endpointing and whisper) and speaks (Kokoro); the page drives the loop.
public record VoiceModeSettings
{
    public VoiceModeEndpointingSettings Endpointing { get; init; } = new();
    public VoiceModeFollowUpSettings FollowUp { get; init; } = new();
    public OpenAiTtsConfig Speech { get; init; } = new();

    // Whisper's own doubt, below which an utterance is not a turn: nobody reads these words before
    // they are sent, unlike a dictation's. Null signals pass, as they do for a satellite.
    public double AvgLogProbThreshold { get; init; } = -1.0;
    public double NoSpeechProbThreshold { get; init; } = 0.6;

    // The longest one request to speak may be; a sentence run is a few hundred characters.
    public int MaxSpeechChars { get; init; } = 2000;
}

// The hub's own values, not the household voice server's: a phone or laptop microphone behind the
// browser's gain control is not a far-field array, and the two never hear the same room.
public record VoiceModeEndpointingSettings
{
    public double SilenceRmsThreshold { get; init; } = 500;
    public int TrailingSilenceMs { get; init; } = 1200;
    public int MaxUtteranceMs { get; init; } = 40_000;
    public int MinSpeechMs { get; init; } = 300;
    public int FloorWindowMs { get; init; } = 3000;
    public double EnterMarginDb { get; init; } = 9;
    public double ExitMarginDb { get; init; } = 4;
    public double PeakDropDb { get; init; } = 10;

    // How long an open microphone waits for somebody to start speaking, the first turn and every
    // follow-up alike.
    public int WindowMs { get; init; } = 7000;

    // A socket that stops sending frames is a page that went away without saying so.
    public int IdleTimeoutMs { get; init; } = 10_000;

    public SilenceGate CreateGate() => new(
        new AdaptiveLevelTracker(
            SilenceRmsThreshold, EnterMarginDb, ExitMarginDb, PeakDropDb, TimeSpan.FromMilliseconds(FloorWindowMs)),
        TimeSpan.FromMilliseconds(TrailingSilenceMs),
        TimeSpan.FromMilliseconds(MaxUtteranceMs),
        TimeSpan.FromMilliseconds(MinSpeechMs),
        noSpeechTimeout: TimeSpan.FromMilliseconds(WindowMs));
}

public record VoiceModeFollowUpSettings
{
    // Runaway cap: the conversation ends after this many consecutive follow-up turns.
    public int MaxTurns { get; init; } = 20;

    // Echo guard: how long after playback drains the microphone stays shut.
    public int PlaybackTailMs { get; init; } = 400;

    // The first run is the one the person waits through, so it goes at the first sentence boundary
    // past a low bar; later runs are covered by audio already playing and are fewer, larger requests.
    public int FirstSegmentMinChars { get; init; } = 40;
    public int SegmentMinChars { get; init; } = 140;

    // How long a spoken turn may go unanswered before the page stops waiting for it.
    public int ReplyTimeoutMs { get; init; } = 120_000;
}