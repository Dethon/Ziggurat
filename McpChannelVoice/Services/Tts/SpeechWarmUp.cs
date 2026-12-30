using Domain.Contracts;
using Domain.DTOs.Voice;
using McpChannelVoice.Settings;

namespace McpChannelVoice.Services.Tts;

// Brings the speech server's model back into memory while somebody is still talking. On a box short of
// memory Kokoro is swapped out between replies: measured 40 minutes after it last spoke, a word took it
// 1.2 s, and the next 0.17 (2026-12-30), and what a person hears first is what pays for it. So a wake has
// it say a sentence nobody hears, seconds before there is a reply to say.
//
// Nothing waits for it or learns that it failed, and it is not metered: nobody asked for that speech.
public sealed class SpeechWarmUp(ITextToSpeech speech, TtsSettings settings, ILogger<SpeechWarmUp> logger)
{
    // As long as what a reply opens with. A single word leaves part of the model where it was: the first
    // sentence after one still read 77 MB back from swap.
    private const string Sentence = "Enseguida te cuento lo que he encontrado sobre eso que me has pedido.";

    private int _going;

    public void Start(string? voice)
    {
        if (settings.WarmUpAtWake && Interlocked.Exchange(ref _going, 1) == 0)
        {
            _ = Task.Run(() => SayAsync(voice));
        }
    }

    private async Task SayAsync(string? voice)
    {
        try
        {
            await foreach (var _ in speech.SynthesizeAsync(
                Sentence, new SynthesisOptions { Voice = voice }, CancellationToken.None))
            {
            }
        }
        catch (Exception ex)
        {
            // The reply asks the same server next, and says what is wrong with it to whoever is waiting.
            logger.LogDebug(ex, "The speech server could not be warmed up");
        }
        finally
        {
            Volatile.Write(ref _going, 0);
        }
    }
}