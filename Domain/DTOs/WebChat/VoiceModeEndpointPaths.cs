using JetBrains.Annotations;

namespace Domain.DTOs.WebChat;

// Voice mode's wire surface, named once for the browser that calls it and the channel server that
// maps it. Both routes sit beside dictation's and take the same hub-minted ticket: listening is a
// dictation whose end the server decides, and speaking stores nothing either.
[PublicAPI]
public static class VoiceModeEndpointPaths
{
    // A WebSocket: 16 kHz mono s16le frames in, VoiceModeHeard events out. The ticket rides the
    // query because a browser cannot put a header on a WebSocket.
    public const string Listen = "/api/voice-mode/listen";

    // Text in, raw PCM out as it is synthesized, at SpeechSampleRateHz mono s16le.
    public const string Speech = "/api/voice-mode/speech";

    public const string TicketQueryParameter = "ticket";

    public const string TicketHeader = "X-Voice-Mode-Ticket";

    public const string SpaceQueryParameter = "space";

    public const int ListenSampleRateHz = 16_000;

    // The rate every satellite's sink is fixed at, which the shared speech client resamples to.
    public const int SpeechSampleRateHz = 22_050;
}

// One event of a listen. The hub sends SpeechEnded as its gate ends the utterance and then exactly
// one of the others, and closes.
[PublicAPI]
public record VoiceModeHeard(string Type, string? Text = null)
{
    // The person stopped talking; the words are being read.
    public const string SpeechEnded = "speech-ended";
    public const string Transcript = "transcript";
    // A window nobody spoke into, or sound whisper could not read as words.
    public const string NoSpeech = "no-speech";
    // Text is the reason, in words for whoever is holding the phone.
    public const string Error = "error";
}

// What the browser is told to say: one sentence run of a reply.
[PublicAPI]
public record VoiceModeSpeech(string Text);

// The numbers the page's loop obeys, handed over so changing one needs no client deploy.
[PublicAPI]
public record VoiceModeOptions(
    int MaxTurns,
    int PlaybackTailMs,
    int FirstSegmentMinChars,
    int SegmentMinChars,
    int ReplyTimeoutMs);