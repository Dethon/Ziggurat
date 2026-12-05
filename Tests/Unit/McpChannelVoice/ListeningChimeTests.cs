using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

public class ListeningChimeTests
{
    [Fact]
    public async Task Stream_YieldsOnePlaybackRateChunk()
    {
        var chunks = new List<AudioChunk>();
        await foreach (var c in ListeningChime.Stream())
        {
            chunks.Add(c);
        }

        chunks.Count.ShouldBe(1);
        chunks[0].Format.SampleRateHz.ShouldBe(22050);
        chunks[0].Format.SampleWidthBytes.ShouldBe(2);
        chunks[0].Format.Channels.ShouldBe(1);
        chunks[0].Data.Length.ShouldBe(7938); // 0.18 s * 22050 Hz * 2 bytes
        chunks[0].Data.ToArray().Any(b => b != 0).ShouldBeTrue();
    }
}