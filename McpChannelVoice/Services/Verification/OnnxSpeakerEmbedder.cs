using System.Buffers.Binary;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace McpChannelVoice.Services.Verification;

// ReDimNet2+ as speaker-model/export.py leaves it: audio in [1, samples], a unit vector out [1, 192]. What it
// makes of the audio first (levelling, mel bands) is inside the model. InferenceSession is thread-safe for
// concurrent Run calls; one instance serves the whole hub.
public sealed class OnnxSpeakerEmbedder(string modelPath) : ISpeakerEmbedder, IDisposable
{
    // A default session takes a thread for every core and spins them between runs, which on a 32-core box made
    // one embedding cost seconds of cores taken from whatever else shares the box. A few threads that sleep
    // between utterances take a thirteenth of the CPU for about ten milliseconds more per
    // embedding (measured on a 32-thread box, 2026-12-02: median 65 ms against 55, 2.6 against 35 core-s
    // over fifteen).
    internal const int Threads = 4;

    private readonly InferenceSession _session = new(modelPath, SessionOptions());

    internal static Microsoft.ML.OnnxRuntime.SessionOptions SessionOptions()
    {
        var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            IntraOpNumThreads = Math.Min(Threads, Environment.ProcessorCount),
            InterOpNumThreads = 1
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        return options;
    }

    public float[] Embed(ReadOnlySpan<byte> pcmS16Le)
    {
        var samples = new float[pcmS16Le.Length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcmS16Le[(2 * i)..]) / 32768f;
        }

        var audio = new DenseTensor<float>(samples, [1, samples.Length]);
        using var results = _session.Run([NamedOnnxValue.CreateFromTensor("audio", audio)]);
        return L2Normalize(results[0].AsEnumerable<float>().ToArray());
    }

    public static float[] L2Normalize(float[] v)
    {
        var norm = Math.Sqrt(v.Sum(x => (double)x * x));
        return norm == 0 ? v : v.Select(x => (float)(x / norm)).ToArray();
    }

    public static double Cosine(float[] a, float[] b) =>
        a.Zip(b, (x, y) => (double)x * y).Sum();

    public void Dispose() => _session.Dispose();
}