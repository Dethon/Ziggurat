using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

public class CapturePauseTests
{
    // Chunks of 100 ms, each told apart by its one repeated byte.
    private static AudioChunk Chunk(byte mark) =>
        new() { Data = Enumerable.Repeat(mark, 3200).ToArray(), Format = AudioFormat.WyomingStandard };

    private static CapturePause Pause(long silenceMs, params byte[] marks) =>
        new([.. marks.Select(Chunk)], new CaptureStats(0, 0, 0, null, TrailingSilenceMs: silenceMs));

    private static byte[] Marks(IReadOnlyList<AudioChunk> audio) => [.. audio.Select(c => c.Data.Span[0])];

    [Fact]
    public void EndedAfter_RepeatsThePausesOwnSilenceForWhatIsStillToCome()
    {
        var pause = Pause(200, 9, 9, 1, 2);

        Marks(pause.EndedAfter(TimeSpan.FromMilliseconds(700))).ShouldBe([9, 9, 1, 2, 1, 2, 1, 2, 1]);
    }

    [Theory]
    [InlineData(200, 200)] // the gate waits no longer than the pause already was
    [InlineData(300, 200)]
    [InlineData(0, 700)] // no silence to repeat
    public void EndedAfter_WithNothingToAdd_IsTheAudioAsItWas(long silenceMs, long trailingSilenceMs)
    {
        var pause = Pause(silenceMs, 9, 9, 1, 2);

        pause.EndedAfter(TimeSpan.FromMilliseconds(trailingSilenceMs)).ShouldBe(pause.Audio);
    }
}