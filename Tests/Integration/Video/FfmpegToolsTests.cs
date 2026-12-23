using Infrastructure.Clients.Video;
using Shouldly;

namespace Tests.Integration.Video;

public class FfmpegToolsTests
{
    // Left alone ffmpeg takes every core it finds. Reading, filtering and writing each have their own threads,
    // so each is held; echo stands in for ffmpeg and says what it was run with.
    [Fact]
    public async Task EveryRun_IsHeldToItsThreads_AtEachStage()
    {
        var run = await new FfmpegTools("echo", threads: 3).FfmpegAsync(["-ss", "1", "-i", "in.mp4", "-an", "out.mp4"], default);

        run.Output.Trim().ShouldBe(
            "-v error -nostdin -y -filter_threads 3 -threads 3 -ss 1 -i in.mp4 -an -threads 3 out.mp4");
    }
}