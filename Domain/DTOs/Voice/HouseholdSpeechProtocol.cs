namespace Domain.DTOs.Voice;

// A household's speech as the deployment's channels ask for it: the chat hub (dictation, voice
// mode) and Telegram (voice notes) reach the household's own voice server through the relay, and
// its whisper and Kokoro answer. The deployment runs neither for anybody.
public static class HouseholdSpeechProtocol
{
    // Asked with GET, whether this household has speech at all: answered by a voice server that is
    // there, and by the relay's gateway status where none is.
    public const string Path = "/api/voice/speech";

    // The recording as the request's body, in the container its Content-Type names; whisper's reading
    // back as a TranscriptionResult.
    public const string TranscribePath = Path + "/transcribe";

    // A HouseholdSpeech in; raw mono 16-bit PCM at SampleRateHz out, streamed as it is made.
    public const string SpeakPath = Path + "/speak";

    public const string LanguageParameter = "language";
    public const string FileNameParameter = "fileName";

    // Which channel the speech is for (VoiceChannels), so the household's totals keep their split.
    // Not one of the relay's own headers: it reaches the voice server.
    public const string ChannelHeader = "X-Ziggurat-Speech-Channel";

    public const int SampleRateHz = 22_050;
}

public record HouseholdSpeech(string Text);