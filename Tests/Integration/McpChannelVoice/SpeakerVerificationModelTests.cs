using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit.Abstractions;

namespace Tests.Integration.McpChannelVoice;

// Exercises the real ONNX speaker-embedding model against the committed piper-voice
// fixtures. Downloads the model once into a temp cache; skips when offline.
public class SpeakerVerificationModelTests(ITestOutputHelper output)
{
    // Same artifact the Dockerfile bakes into the image (same URL, same SHA pin).
    public const string ModelUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_eres2netv2_sv_zh-cn_16k-common.onnx";

    // Model-specific cache name: a stale cache from a previous model must not be reused.
    private static readonly string _cachePath =
        Path.Combine(Path.GetTempPath(), "jackbot-speaker-embedding-eres2netv2.onnx");

    private static string FixtureRoot => Path.Combine(
        AppContext.BaseDirectory, "Integration", "McpChannelVoice", "Fixtures", "speaker-wavs");

    private static async Task<string?> TryGetModelAsync()
    {
        if (File.Exists(_cachePath) && new FileInfo(_cachePath).Length > 5_000_000)
        {
            return _cachePath;
        }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            var bytes = await http.GetByteArrayAsync(ModelUrl);
            await File.WriteAllBytesAsync(_cachePath, bytes);
            return _cachePath;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] Pcm(string wavPath)
    {
        // Fixture WAVs are canonical 44-byte-header PCM produced by ffmpeg.
        var bytes = File.ReadAllBytes(wavPath);
        return bytes[44..];
    }

    [SkippableFact]
    public async Task Embeddings_SeparateEnrolledSpeakerFromStranger()
    {
        var model = await TryGetModelAsync();
        Skip.If(model is null, "speaker model not downloadable (offline?)");

        using var embedder = new OnnxSpeakerEmbedder(model!);
        var profiles = new SpeakerProfileStore(
            FixtureRoot, embedder, NullLogger<SpeakerProfileStore>.Instance).Load();
        profiles.Count.ShouldBe(2);
        var alice = profiles.Single(p => p.Name == "alice");
        var bob = profiles.Single(p => p.Name == "bob");

        var aliceProbe = embedder.Embed(Pcm(Path.Combine(FixtureRoot, "alice-probe.wav")));
        var bobProbe = embedder.Embed(Pcm(Path.Combine(FixtureRoot, "bob-probe.wav")));

        var aliceSame = MaxCosine(aliceProbe, alice);
        var aliceCross = MaxCosine(aliceProbe, bob);
        var bobSame = MaxCosine(bobProbe, bob);
        var bobCross = MaxCosine(bobProbe, alice);
        output.WriteLine($"alice same={aliceSame:F3} cross={aliceCross:F3}");
        output.WriteLine($"bob   same={bobSame:F3} cross={bobCross:F3}");

        aliceSame.ShouldBeGreaterThan(aliceCross + 0.15);
        bobSame.ShouldBeGreaterThan(bobCross + 0.15);
        // Shipped SimilarityThreshold (SpeakerVerificationSettings): enrolled voices must clear it.
        aliceSame.ShouldBeGreaterThan(0.70);
        bobSame.ShouldBeGreaterThan(0.70);
    }

    // The check made at a pause is given the silence still to come (CapturePause.EndedAfter), or everybody,
    // a stranger too, clears bars tuned on whole captures by more than they should. Room noise throughout.
    [SkippableFact]
    public async Task ACaptureCheckedAtItsPause_ScoresAsTheWholeOneWould()
    {
        var model = await TryGetModelAsync();
        Skip.If(model is null, "speaker model not downloadable (offline?)");

        using var embedder = new OnnxSpeakerEmbedder(model!);
        var profiles = new SpeakerProfileStore(
            FixtureRoot, embedder, NullLogger<SpeakerProfileStore>.Instance).Load();
        const int pausedAfterMs = 400;
        const int endedAfterMs = 1200;

        foreach (var (probe, speechMs) in new[] { ("alice", 900), ("alice", 1800), ("bob", 900), ("bob", 1800) })
        {
            var speech = Pcm(Path.Combine(FixtureRoot, $"{probe}-probe.wav"))[..(speechMs * 32)];
            var whole = InARoom(speech, endedAfterMs);
            var paused = whole[..^((endedAfterMs - pausedAfterMs) / 20)];
            var pause = new CapturePause(
                paused, new CaptureStats(0, 0, speechMs, null, TrailingSilenceMs: pausedAfterMs));
            var checkedAtThePause = pause.EndedAfter(TimeSpan.FromMilliseconds(endedAfterMs));

            foreach (var profile in profiles)
            {
                double score(IReadOnlyList<AudioChunk> audio) =>
                    MaxCosine(embedder.Embed([.. audio.SelectMany(c => c.Data.ToArray())]), profile);
                var (atPause, atEnd, cutShort) = (score(checkedAtThePause), score(whole), score(paused));
                output.WriteLine(
                    $"{probe} {speechMs} ms against {profile.Name}: {atPause:F3} at the pause, {atEnd:F3} whole, {cutShort:F3} cut short");

                atPause.ShouldBe(atEnd, 0.015);
            }
        }
    }

    // 300 ms of the room, the speech in it, then this much more of the room, in the satellite's 20 ms chunks.
    private static AudioChunk[] InARoom(byte[] speech, int silenceMs)
    {
        var random = new Random(speech.Length);
        var samples = new byte[(300 * 32) + speech.Length + (silenceMs * 32)];
        speech.CopyTo(samples, 300 * 32);
        for (var i = 0; i < samples.Length; i += 2)
        {
            var noise = 60 * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            var sample = (short)Math.Clamp(BitConverter.ToInt16(samples, i) + noise, short.MinValue, short.MaxValue);
            BitConverter.TryWriteBytes(samples.AsSpan(i), sample);
        }

        return [.. samples.Chunk(640).Select(c => new AudioChunk { Data = c, Format = AudioFormat.WyomingStandard })];
    }

    [SkippableFact]
    public async Task Verifier_AcceptsEnrolledRejectsStranger_WithRealModel()
    {
        var model = await TryGetModelAsync();
        Skip.If(model is null, "speaker model not downloadable (offline?)");

        using var embedder = new OnnxSpeakerEmbedder(model!);
        var aliceOnly = Path.Combine(Path.GetTempPath(), $"voices-{Guid.NewGuid()}");
        try
        {
            Directory.CreateDirectory(Path.Combine(aliceOnly, "alice"));
            foreach (var wav in Directory.EnumerateFiles(Path.Combine(FixtureRoot, "alice")))
            {
                File.Copy(wav, Path.Combine(aliceOnly, "alice", Path.GetFileName(wav)));
            }
            // 0.7 matches the shipped SpeakerVerificationSettings default and sits cleanly in
            // the measured ERes2NetV2 gap for these fixtures (same ~0.92-0.96, cross ~0.26-0.27);
            // satellites refine it further in the field via SatelliteConfig.Verification.
            var verifier = new SpeakerVerifier(
                new SpeakerVerificationSettings { Enabled = true, SimilarityThreshold = 0.7 },
                () => (embedder, new SpeakerProfileStore(
                    aliceOnly, embedder, NullLogger<SpeakerProfileStore>.Instance).Load()),
                NullLogger<SpeakerVerifier>.Instance);
            var config = new SatelliteConfig { Identity = "household", Room = "office" };

            var aliceResult = await verifier.VerifyAsync(
                [Chunk(Pcm(Path.Combine(FixtureRoot, "alice-probe.wav")))], 2000, config, default);
            var bobResult = await verifier.VerifyAsync(
                [Chunk(Pcm(Path.Combine(FixtureRoot, "bob-probe.wav")))], 2000, config, default);

            aliceResult.Decision.ShouldBe(SpeakerDecision.Accepted);
            aliceResult.BestMatch.ShouldBe("alice");
            bobResult.Decision.ShouldBe(SpeakerDecision.Rejected);
        }
        finally
        {
            Directory.Delete(aliceOnly, true);
        }
    }

    // Mirrors production scoring: a profile scores as its best prototype.
    private static double MaxCosine(float[] probe, SpeakerProfile profile) =>
        profile.Prototypes.Max(e => OnnxSpeakerEmbedder.Cosine(probe, e));

    private static AudioChunk Chunk(byte[] pcm) => new()
    {
        Data = pcm,
        Format = AudioFormat.WyomingStandard
    };
}