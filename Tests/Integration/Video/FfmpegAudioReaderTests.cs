using System.Globalization;
using System.Runtime.CompilerServices;
using Domain.Contracts;
using Infrastructure.Clients.Video;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Video;

// A recording the model reads, made small by real ffmpeg: a window of it at most ten minutes long, as
// mono MP3 at a low bitrate, read through the demuxers of the containers it is recorded in alone.
public class FfmpegAudioReaderTests
{
    private readonly FfmpegAudioReader _reader = new(
        new AudioReadSettings(), new FfmpegTools(), new ReadGate(2), NullLogger<FfmpegAudioReader>.Instance);

    [SkippableTheory]
    [InlineData("mp3")]
    [InlineData("m4a")]
    [InlineData("aac")]
    [InlineData("wav")]
    [InlineData("ogg")]
    [InlineData("opus")]
    [InlineData("flac")]
    public async Task EveryContainerARecordingComesIn_IsMadeIntoASmallMp3(string extension)
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.Recording(extension)), 0, null, false, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.DurationSeconds.ShouldBe(3, tolerance: 0.2);
        made.Stills.ShouldBeEmpty();
        var probe = await TestClips.ProbeAsync(made.Clip.ShouldNotBeNull());
        probe["format"]!["format_name"]!.GetValue<string>().ShouldBe("mp3");
        probe["streams"]!.AsArray().ShouldHaveSingleItem()!["codec_name"]!.GetValue<string>().ShouldBe("mp3");
    }

    [SkippableFact]
    public async Task ALongRecording_IsPlayedItsFirstTenMinutes_Small()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.Recording("mp3", 660)), 0, null, false, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.DurationSeconds.ShouldBe(660, tolerance: 1);
        (made.FromSeconds, made.ToSeconds).ShouldBe((0d, 600d));
        double.Parse((await TestClips.ProbeAsync(made.Clip.ShouldNotBeNull()))["format"]!["duration"]!.GetValue<string>(),
            CultureInfo.InvariantCulture).ShouldBe(600, tolerance: 1);
        // 32 kbps: about 2.4 MB for the ten minutes.
        made.Clip.Length.ShouldBeLessThan(2_600_000);
    }

    [SkippableFact]
    public async Task AnOffsetAndALimit_PickTheStretch()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.Recording("ogg", 30)), 10, 5, false, default))
            .ShouldBeOfType<MediaReading.Made>();

        (made.FromSeconds, made.ToSeconds).ShouldBe((10d, 15d));
        double.Parse((await TestClips.ProbeAsync(made.Clip.ShouldNotBeNull()))["format"]!["duration"]!.GetValue<string>(),
            CultureInfo.InvariantCulture).ShouldBe(5, tolerance: 0.3);
    }

    // A cover picture is a video stream, and the first one: the sound is still what is played.
    [SkippableFact]
    public async Task ARecordingWithItsCover_IsPlayedWithoutIt()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.RecordingWithCover()), 0, null, false, default))
            .ShouldBeOfType<MediaReading.Made>();

        (await TestClips.ProbeAsync(made.Clip.ShouldNotBeNull()))["streams"]!.AsArray().ShouldHaveSingleItem()!["codec_type"]!
            .GetValue<string>().ShouldBe("audio");
    }

    [SkippableFact]
    public async Task AStartPastTheEnd_IsRefusedNamingTheLength()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var refused = (await _reader.ReadAsync(Chunks(await TestClips.Recording("wav")), 90, null, false, default))
            .ShouldBeOfType<MediaReading.Refused>();

        refused.DurationSeconds.ShouldNotBeNull().ShouldBe(3, tolerance: 0.2);
        refused.Reason.ShouldContain("past its end");
    }

    // Only the containers recordings come in are opened: a Sun audio file is sound ffmpeg could play and
    // a playlist is text pointing elsewhere. A file with no sound in it has nothing to play.
    [SkippableTheory]
    [InlineData("au")]
    [InlineData("playlist")]
    [InlineData("video")]
    public async Task AnythingElse_IsRefused(string what)
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);
        var bytes = what switch
        {
            "au" => await TestClips.Recording("au"),
            "playlist" => "#EXTM3U\n#EXTINF:3,\nfile:///etc/passwd\n"u8.ToArray(),
            _ => await TestClips.Silent()
        };

        var refused = (await _reader.ReadAsync(Chunks(bytes), 0, null, false, default)).ShouldBeOfType<MediaReading.Refused>();

        refused.Reason.ShouldContain("could not be read as audio");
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