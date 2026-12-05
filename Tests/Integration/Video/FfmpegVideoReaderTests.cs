using System.Runtime.CompilerServices;
using Domain.Contracts;
using Infrastructure.Clients.Video;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Video;

// A video the model reads, made small by real ffmpeg: a window of it at most a minute long, kept with
// its sound, its short side shrunk, and a few stills; a start past the end or a file that is no video
// is said rather than thrown.
public class FfmpegVideoReaderTests
{
    private readonly FfmpegVideoReader _reader = new(
        new VideoReadSettings(),
        new VideoWork(new FfmpegTools(), NullLogger<VideoWork>.Instance),
        new ReadGate(2),
        NullLogger<FfmpegVideoReader>.Instance,
        new FfmpegAudioReader(new AudioReadSettings(), new FfmpegTools(), new ReadGate(2), NullLogger<FfmpegAudioReader>.Instance));

    [SkippableFact]
    public async Task ALongVideo_IsShownItsFirstMinute_WithItsSound_Shrunk()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.LongWithSound(75)), 0, null, false, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.DurationSeconds.ShouldBe(75, tolerance: 0.5);
        (made.FromSeconds, made.ToSeconds).ShouldBe((0d, 60d));
        var probe = await TestClips.ProbeAsync(made.Clip.ShouldNotBeNull());
        var streams = probe["streams"]!.AsArray();
        streams.Select(s => s!["codec_type"]!.GetValue<string>()).ShouldBe(["video", "audio"], ignoreOrder: true);
        var picture = streams.Single(s => s!["codec_type"]!.GetValue<string>() == "video")!;
        picture["codec_name"]!.GetValue<string>().ShouldBe("h264");
        picture["height"]!.GetValue<int>().ShouldBe(480);
        double.Parse(probe["format"]!["duration"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBe(60, tolerance: 0.5);
        // A minute of busy test pattern stays a few megabytes under the bitrate ceiling.
        made.Clip.Length.ShouldBeLessThan(6 * 1024 * 1024);
        made.Stills.Count.ShouldBeInRange(6, 8);
        made.Stills.ShouldAllBe(s => s.AtSeconds >= 0 && s.AtSeconds <= 60 && s.Jpeg[0] == 0xFF && s.Jpeg[1] == 0xD8);
    }

    // For a model that only sees pictures: the stills, and no clip spent on a model that would never see it.
    [SkippableFact]
    public async Task StillsOnly_MakesTheStills_AndNoClip()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.LongWithSound(75)), 0, null, true, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.Clip.ShouldBeNull();
        (made.FromSeconds, made.ToSeconds).ShouldBe((0d, 60d));
        made.Stills.Count.ShouldBeInRange(6, 8);
    }

    [SkippableFact]
    public async Task AStartNearTheEnd_ShowsWhatIsLeft_AndStillsFromThatStretch()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.LongWithSound(75)), 65, null, false, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.FromSeconds.ShouldBe(65);
        made.ToSeconds.ShouldBe(75, tolerance: 0.5);
        made.Stills.ShouldAllBe(s => s.AtSeconds >= 65);
    }

    [SkippableFact]
    public async Task ALimit_ShortensTheStretch()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.LongWithSound(75)), 10, 5, false, default))
            .ShouldBeOfType<MediaReading.Made>();

        (made.FromSeconds, made.ToSeconds).ShouldBe((10d, 15d));
    }

    [SkippableFact]
    public async Task AStartPastTheEnd_IsRefusedNamingTheLength()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var refused = (await _reader.ReadAsync(Chunks(await TestClips.Silent()), 90, null, false, default))
            .ShouldBeOfType<MediaReading.Refused>();

        refused.DurationSeconds.ShouldNotBeNull().ShouldBe(3, tolerance: 0.5);
        refused.Reason.ShouldContain("past its end");
    }

    [SkippableFact]
    public async Task AFileThatIsNoVideo_IsRefused()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var refused = (await _reader.ReadAsync(Chunks("not a video at all"u8.ToArray()), 0, null, false, default))
            .ShouldBeOfType<MediaReading.Refused>();

        refused.Reason.ShouldContain("could not be read as a video");
    }

    // A browser records sound alone as WebM too: read in the same pass as the recording it is, a small MP3
    // over the recording's window, rather than refused as no video.
    [SkippableFact]
    public async Task AWebMHoldingOnlySound_IsHeardAsARecording()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var heard = (await _reader.ReadAsync(Chunks(await TestClips.SoundOnlyWebM(90)), 0, null, false, default))
            .ShouldBeOfType<MediaReading.Heard>();

        heard.Recording.DurationSeconds.ShouldBe(90, tolerance: 0.5);
        // The recording's window, not a video's minute.
        heard.Recording.ToSeconds.ShouldBe(90, tolerance: 0.5);
        heard.Recording.Stills.ShouldBeEmpty();
        var probe = await TestClips.ProbeAsync(heard.Recording.Clip!);
        probe["format"]!["format_name"]!.GetValue<string>().ShouldBe("mp3");
    }

    // What a browser's recorder writes states no length anywhere; it is still read.
    [SkippableFact]
    public async Task ARecordersWebMWithNoStatedLength_IsRead()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.Recorder(6)), 0, null, false, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.DurationSeconds.ShouldBe(6, tolerance: 0.5);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Chunks(
        byte[] bytes, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        for (var at = 0; at < bytes.Length; at += 64 * 1024)
        {
            ct.ThrowIfCancellationRequested();
            yield return bytes.AsMemory(at, Math.Min(64 * 1024, bytes.Length - at));
        }
    }
}