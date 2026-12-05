using McpChannelVoice.Services.Verification;
using Shouldly;

namespace Tests.Unit.McpChannelVoice.Verification;

public class EmbeddingMathTests
{
    [Fact]
    public void L2Normalize_ZeroVector_ReturnsZeroVector()
    {
        OnnxSpeakerEmbedder.L2Normalize([0f, 0f]).ShouldBe([0f, 0f]);
    }

    // A default session takes a thread per core and spins them between runs: on a 32-core box one
    // embedding cost eleven seconds of cores, taken from whatever else the voice box runs.
    [Fact]
    public void TheModel_RunsOnAFewThreads()
    {
        using var options = OnnxSpeakerEmbedder.SessionOptions();

        options.IntraOpNumThreads.ShouldBeInRange(1, OnnxSpeakerEmbedder.Threads);
        options.InterOpNumThreads.ShouldBe(1);
    }
}