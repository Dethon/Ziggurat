using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Integration.Fixtures;
using Xunit.Abstractions;

namespace Tests.Integration.McpChannelVoice;

// The real speaker model against the committed piper voices; skips where it cannot be built.
public class SpeakerVerificationModelTests(ITestOutputHelper output)
{
    private static string FixtureRoot => Path.Combine(
        AppContext.BaseDirectory, "Integration", "McpChannelVoice", "Fixtures", "speaker-wavs");

    private static byte[] Pcm(string wavPath)
    {
        // Fixture WAVs are canonical 44-byte-header PCM produced by ffmpeg.
        var bytes = File.ReadAllBytes(wavPath);
        return bytes[44..];
    }

    [SkippableFact]
    public async Task Embeddings_SeparateEnrolledSpeakerFromStranger()
    {
        var (model, skipReason) = await SpeakerModel.GetAsync();
        Skip.If(model is null, skipReason);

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
        // Enrolled voices must clear the shipped bar to be named.
        var bar = new SpeakerVerificationSettings().IdentifyThreshold;
        aliceSame.ShouldBeGreaterThan(bar);
        bobSame.ShouldBeGreaterThan(bar);
    }

    [SkippableFact]
    public async Task Verifier_AcceptsEnrolledRejectsStranger_WithRealModel()
    {
        var (model, skipReason) = await SpeakerModel.GetAsync();
        Skip.If(model is null, skipReason);

        using var embedder = new OnnxSpeakerEmbedder(model!);
        var aliceOnly = Path.Combine(Path.GetTempPath(), $"voices-{Guid.NewGuid()}");
        try
        {
            Directory.CreateDirectory(Path.Combine(aliceOnly, "alice"));
            foreach (var wav in Directory.EnumerateFiles(Path.Combine(FixtureRoot, "alice")))
            {
                File.Copy(wav, Path.Combine(aliceOnly, "alice", Path.GetFileName(wav)));
            }
            var verifier = new SpeakerVerifier(
                new SpeakerVerificationSettings { Enabled = true },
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