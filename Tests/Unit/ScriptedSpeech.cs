using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.DTOs.Voice;
using Domain.DTOs.WebChat;

namespace Tests.Unit;

// Kokoro, as far as an endpoint is concerned: what it was asked to say and with which options, and
// the chunks it answers with.
internal sealed class ScriptedSpeech : ITextToSpeech
{
    public IReadOnlyList<byte[]> Chunks { get; set; } = [[0, 0]];
    public Exception? Fails { get; set; }
    public List<string> Said { get; } = [];
    public List<SynthesisOptions> Options { get; } = [];

    public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(
        string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        Said.Add(text);
        Options.Add(options);
        await Task.Yield();
        if (Fails is not null)
        {
            throw Fails;
        }

        foreach (var chunk in Chunks)
        {
            yield return new AudioChunk
            {
                Data = chunk,
                Format = new AudioFormat
                {
                    SampleRateHz = VoiceModeEndpointPaths.SpeechSampleRateHz,
                    SampleWidthBytes = 2,
                    Channels = 1
                }
            };
        }
    }
}