using System.Runtime.CompilerServices;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Infrastructure.Clients.Video;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Video;

// A video the model reads, made small by real ffmpeg: a window of it, kept with its sound, its short
// side shrunk, and a few stills; a start past the end or a file that is no video is said rather than
// thrown.
//
// The window here is six seconds of an eight-second video, not the shipped minute of a longer one:
// what cuts a stretch to the window is the same line whatever the setting says, and a minute encoded
// for each of four cases was most of this class's ten seconds of a core.
public class FfmpegVideoReaderTests
{
    private const double Window = 6;
    private const double Length = 8;

    private readonly FfmpegVideoReader _reader = Reader(new VideoReadSettings { WindowSeconds = Window });

    private static FfmpegVideoReader Reader(VideoReadSettings settings, AudioReadSettings? sound = null) => new(
        settings,
        new VideoWork(new FfmpegTools(), NullLogger<VideoWork>.Instance),
        new ReadGate(2),
        NullLogger<FfmpegVideoReader>.Instance,
        new FfmpegAudioReader(sound ?? new AudioReadSettings(), new FfmpegTools(), new ReadGate(2), NullLogger<FfmpegAudioReader>.Instance));

    [SkippableFact]
    public async Task AVideoLongerThanTheWindow_IsShownItsFirstWindow_WithItsSound_Shrunk()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.LongWithSound(Length)), new MediaAsk(), default))
            .ShouldBeOfType<MediaReading.Made>();

        made.DurationSeconds.ShouldBe(Length, tolerance: 0.5);
        (made.FromSeconds, made.ToSeconds).ShouldBe((0d, Window));
        var probe = await TestClips.ProbeAsync(made.Clip.ShouldNotBeNull());
        var streams = probe["streams"]!.AsArray();
        streams.Select(s => s!["codec_type"]!.GetValue<string>()).ShouldBe(["video", "audio"], ignoreOrder: true);
        var picture = streams.Single(s => s!["codec_type"]!.GetValue<string>() == "video")!;
        picture["codec_name"]!.GetValue<string>().ShouldBe("h264");
        picture["height"]!.GetValue<int>().ShouldBe(480);
        double.Parse(probe["format"]!["duration"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBe(Window, tolerance: 0.5);
        // Busy test pattern stays under the bitrate ceiling: 600 kbps of picture and its sound.
        made.Clip.Length.ShouldBeLessThan(600 * 1024);
        made.Stills.Count.ShouldBeInRange(6, 8);
        made.Stills.ShouldAllBe(s => s.AtSeconds >= 0 && s.AtSeconds <= Window && s.Jpeg[0] == 0xFF && s.Jpeg[1] == 0xD8);
    }

    // For a model that only sees pictures: the stills, and no clip spent on a model that would never see it.
    [SkippableFact]
    public async Task StillsOnly_MakesTheStills_AndNoClip()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.LongWithSound(Length)), new MediaAsk { StillsOnly = true }, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.Clip.ShouldBeNull();
        (made.FromSeconds, made.ToSeconds).ShouldBe((0d, Window));
        made.Stills.Count.ShouldBeInRange(6, 8);
    }

    // A rate asked for: frames evenly spaced from the start asked for, each at its own moment.
    [SkippableFact]
    public async Task AFrameRate_ShowsEvenlySpacedFrames_EachAtItsMoment()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(
                Chunks(await TestClips.LongWithSound(Length)),
                new MediaAsk(2, 3) { StillsOnly = true, FramesPerSecond = 2, FrameSize = 200 }, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.Clip.ShouldBeNull();
        (made.FromSeconds, made.ToSeconds).ShouldBe((2d, 5d));
        made.Stills.Select(s => s.AtSeconds).ShouldBe([2, 2.5, 3, 3.5, 4, 4.5]);
        PictureFile.Of(made.Stills[0].Jpeg).ShouldBe(new PictureFile("image/jpeg", 200));
    }

    // A screen recording draws a frame only when something changes. Each frame shown is the one that was on
    // screen at its moment, never the next one to come.
    [SkippableFact]
    public async Task AFrame_IsWhatWasOnScreenThen_ThoughTheVideoDrawsUnevenly()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(
                Chunks(await TestClips.ScreenRecording()),
                new MediaAsk(2, 6) { StillsOnly = true, FramesPerSecond = 1 }, default))
            .ShouldBeOfType<MediaReading.Made>();

        // Drawn at 0, 1.3, 5.65 and 6, each lighter than the last: the second is on screen from 2 to 5, the
        // fourth from 6 on.
        var shades = new List<int>();
        foreach (var still in made.Stills)
        {
            shades.Add(await TestClips.ShadeAsync(still.Jpeg));
        }

        shades.Distinct().Count().ShouldBe(2);
        shades.Take(4).Distinct().ShouldHaveSingleItem().ShouldBeInRange(60, 110);
        shades.Skip(4).Distinct().ShouldHaveSingleItem().ShouldBeGreaterThan(180);
    }

    // Frames far apart are each sought on their own, and answer the same: at 5.5 seconds the second is still up.
    [SkippableFact]
    public async Task FramesFarApart_AreWhatWasOnScreenThen()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(
                Chunks(await TestClips.ScreenRecording()),
                new MediaAsk { StillsOnly = true, FramesPerSecond = 1 / 5.5 }, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.Stills.Select(s => s.AtSeconds).ShouldBe([0, 5.5]);
        (await TestClips.ShadeAsync(made.Stills[1].Jpeg)).ShouldBeInRange(60, 110);
    }

    [SkippableFact]
    public async Task SoundAskedFor_ComesApart_OverTheSameStretch()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(
                Chunks(await TestClips.LongWithSound(Length)),
                new MediaAsk(1, 2) { StillsOnly = true, FramesPerSecond = 1, Sound = true }, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.Stills.Count.ShouldBe(2);
        var probe = await TestClips.ProbeAsync(made.Sound.ShouldNotBeNull());
        probe["streams"]!.AsArray().ShouldHaveSingleItem()!["codec_name"]!.GetValue<string>().ShouldBe("mp3");
        double.Parse(probe["format"]!["duration"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBe(2, tolerance: 0.2);
    }

    // The two are one stretch, so a slow rate with sound goes no further than one read plays.
    [SkippableFact]
    public async Task SoundAskedFor_HoldsTheStretchToWhatOneReadPlays()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await Reader(new VideoReadSettings(), new AudioReadSettings { WindowSeconds = 3 }).ReadAsync(
                Chunks(await TestClips.LongWithSound(Length)),
                new MediaAsk { StillsOnly = true, FramesPerSecond = 0.5, Sound = true }, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.ToSeconds.ShouldBe(3);
    }

    [SkippableFact]
    public async Task AVideoWithNoSound_GivesItsFramesAlone()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(
                Chunks(await TestClips.ScreenRecording()), new MediaAsk { StillsOnly = true, Sound = true }, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.Sound.ShouldBeNull();
        made.Stills.ShouldNotBeEmpty();
    }

    // A slow rate looks over more of a video than a clip's window: what bounds it is how many frames one
    // read shows.
    [SkippableFact]
    public async Task ASlowFrameRate_ReadsPastTheClipsWindow()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(
                Chunks(await TestClips.LongWithSound(Length)),
                new MediaAsk { StillsOnly = true, FramesPerSecond = 0.5 }, default))
            .ShouldBeOfType<MediaReading.Made>();

        made.ToSeconds.ShouldBe(Length, tolerance: 0.5);
        made.Stills.Select(s => s.AtSeconds).ShouldBe([0, 2, 4, 6]);
    }

    [SkippableFact]
    public async Task MoreFramesThanOneReadShows_ShortensTheStretch()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await Reader(new VideoReadSettings { WindowSeconds = Window, MaxFrames = 6 }).ReadAsync(
                Chunks(await TestClips.LongWithSound(Length)),
                new MediaAsk(1) { StillsOnly = true, FramesPerSecond = 3 }, default))
            .ShouldBeOfType<MediaReading.Made>();

        (made.FromSeconds, made.ToSeconds).ShouldBe((1d, 3d));
        made.Stills.Count.ShouldBe(6);
    }

    [SkippableFact]
    public async Task FramesTooLargeTogether_AreRefused_SayingHowToAskForLess()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var refused = (await Reader(new VideoReadSettings { MaxClipBytes = 1_000 }).ReadAsync(
                Chunks(await TestClips.LongWithSound(Length)),
                new MediaAsk { StillsOnly = true, FramesPerSecond = 1 }, default))
            .ShouldBeOfType<MediaReading.Refused>();

        refused.Reason.ShouldContain("smaller or fewer frames");
    }

    [SkippableFact]
    public async Task AStartNearTheEnd_ShowsWhatIsLeft_AndStillsFromThatStretch()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.LongWithSound(Length)), new MediaAsk(5), default))
            .ShouldBeOfType<MediaReading.Made>();

        made.FromSeconds.ShouldBe(5);
        made.ToSeconds.ShouldBe(Length, tolerance: 0.5);
        made.Stills.ShouldAllBe(s => s.AtSeconds >= 5);
    }

    [SkippableFact]
    public async Task ALimit_ShortensTheStretch()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var made = (await _reader.ReadAsync(Chunks(await TestClips.LongWithSound(Length)), new MediaAsk(2, 3), default))
            .ShouldBeOfType<MediaReading.Made>();

        (made.FromSeconds, made.ToSeconds).ShouldBe((2d, 5d));
    }

    [SkippableFact]
    public async Task AStartPastTheEnd_IsRefusedNamingTheLength()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var refused = (await _reader.ReadAsync(Chunks(await TestClips.Silent()), new MediaAsk(90), default))
            .ShouldBeOfType<MediaReading.Refused>();

        refused.DurationSeconds.ShouldNotBeNull().ShouldBe(3, tolerance: 0.5);
        refused.Reason.ShouldContain("past its end");
    }

    [SkippableFact]
    public async Task AFileThatIsNoVideo_IsRefused()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var refused = (await _reader.ReadAsync(Chunks("not a video at all"u8.ToArray()), new MediaAsk(), default))
            .ShouldBeOfType<MediaReading.Refused>();

        refused.Reason.ShouldContain("could not be read as a video");
    }

    // A browser records sound alone as WebM too: read in the same pass as the recording it is, a small MP3
    // over the recording's window, rather than refused as no video.
    [SkippableFact]
    public async Task AWebMHoldingOnlySound_IsHeardAsARecording()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var heard = (await _reader.ReadAsync(Chunks(await TestClips.SoundOnlyWebM(90)), new MediaAsk(), default))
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

        var made = (await _reader.ReadAsync(Chunks(await TestClips.Recorder(6)), new MediaAsk(), default))
            .ShouldBeOfType<MediaReading.Made>();

        made.DurationSeconds.ShouldBe(6, tolerance: 0.5);
    }

    // An empty recording is still a file, which a model would be sent as something to hear.
    [SkippableFact]
    public async Task AStretchPastTheEndOfTheSound_HasNone()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);
        var clip = await TestClips.SoundThatStops(10, 3);

        var silent = (await _reader.ReadAsync(
            Chunks(clip), new MediaAsk(6, 3) { StillsOnly = true, FramesPerSecond = 1, Sound = true }, default)).ShouldBeOfType<MediaReading.Made>();
        var partly = (await _reader.ReadAsync(
            Chunks(clip), new MediaAsk(1, 5) { StillsOnly = true, FramesPerSecond = 1, Sound = true }, default)).ShouldBeOfType<MediaReading.Made>();

        silent.Stills.ShouldNotBeEmpty();
        silent.Sound.ShouldBeNull();
        partly.Sound.ShouldNotBeNull();
    }

    // A file still being written, or a mount that says less than there is: no more is read than was to be.
    [SkippableFact]
    public async Task AFileLongerThanItSays_IsReadNoFurtherThanItsTwoEnds()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);
        long pulled = 0;
        IMediaReader reader = Reader(new VideoReadSettings { DetailBytes = Ends });

        (await reader.DescribeAsync(new MediaSource(10 * Ends, _ => endless()), default)).ShouldBeNull();

        pulled.ShouldBeLessThan(3 * Ends);

        async IAsyncEnumerable<ReadOnlyMemory<byte>> endless()
        {
            while (pulled < 1000 * Ends)
            {
                await Task.Yield();
                pulled += 10_000;
                yield return new byte[10_000];
            }
        }
    }

    // The time is for the wait too: another household's slow mount holds up a look, and never past this.
    [SkippableFact]
    public async Task ALookThatWaitsItsTurn_GivesUpInItsTime()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);
        IMediaReader reader = Reader(new VideoReadSettings { DetailTimeoutSeconds = 1, MaxConcurrent = 1 });
        var clip = await TestClips.WebM();
        using var slow = new CancellationTokenSource();

        var looks = Enumerable.Range(0, 4).Select(_ => reader.DescribeAsync(new MediaSource(clip.Length, _ => never()), slow.Token)).ToList();
        var took = System.Diagnostics.Stopwatch.StartNew();

        (await Task.WhenAll(looks)).ShouldAllBe(told => told == null);
        took.Elapsed.TotalSeconds.ShouldBeLessThan(2.5);

        static async IAsyncEnumerable<ReadOnlyMemory<byte>> never([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }
    }

    // What a video says of itself, told from its two ends: a phone writes it last, so its start alone says
    // nothing, and the megabytes between are never pulled.
    [SkippableFact]
    public async Task APhonesVideo_SaysWhatItIs_FromItsTwoEnds()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);
        var clip = await TestClips.WithSound();

        var (told, asked, pulled) = await DescribeAsync(clip);

        told.ShouldBe(new FsVideoInfo { DurationSeconds = 4, Width = 1280, Height = 720, FramesPerSecond = 30, HasSound = true });
        asked.ShouldBe([0, clip.Length - Ends]);
        pulled.ShouldBeLessThan(clip.Length);
    }

    [SkippableFact]
    public async Task ABrowsersVideo_SaysWhatItIs_FromItsStartAlone()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var (told, asked, _) = await DescribeAsync(await TestClips.WebM());

        (told!.Width, told.Height, told.FramesPerSecond, told.HasSound).ShouldBe((1280, 720, 10d, true));
        told.DurationSeconds!.Value.ShouldBe(3, tolerance: 0.2);
        asked.ShouldBe([0]);
    }

    // Its size as it is watched: the picture is stored sideways and turned as it plays.
    [SkippableFact]
    public async Task AVideoFilmedUpright_IsToldUpright_AndOneWithNoSoundHasNone()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var (told, _, _) = await DescribeAsync(await TestClips.Rotated());

        told.ShouldBe(new FsVideoInfo { DurationSeconds = 3, Width = 720, Height = 1280, FramesPerSecond = 10, HasSound = false });
    }

    // A part of such a file gives away the part's length and no more, which would be read as the video's.
    [SkippableFact]
    public async Task ALengthTheFileDoesNotState_IsLeftOut_UnlessTheWholeOfItWasRead()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);
        var clip = await TestClips.Fragmented();

        var (part, _, _) = await DescribeAsync(clip);
        var (whole, _, _) = await DescribeAsync(clip, clip.Length);

        (part!.Width, part.HasSound, part.DurationSeconds).ShouldBe((1280, true, null));
        whole!.DurationSeconds!.Value.ShouldBe(4, tolerance: 0.2);
        (await DescribeAsync(await TestClips.Recorder(3))).Told!.DurationSeconds.ShouldBeNull();
    }

    [SkippableFact]
    public async Task AVoiceRecordedAsAVideo_HasSoundAndNoPicture_AndWhatIsNoVideoSaysNothing()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);

        var (voice, _, _) = await DescribeAsync(await TestClips.SoundOnlyWebM());
        var (nothing, _, _) = await DescribeAsync([.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 31 >> 3))]);

        (voice!.Width, voice.Height, voice.FramesPerSecond, voice.HasSound).ShouldBe((null, null, null, true));
        nothing.ShouldBeNull();
    }

    private const int Ends = 100_000;

    private static async Task<(FsVideoInfo? Told, IReadOnlyList<long> Asked, long Pulled)> DescribeAsync(byte[] bytes, int ends = Ends)
    {
        List<long> asked = [];
        long pulled = 0;
        IMediaReader reader = Reader(new VideoReadSettings { DetailBytes = ends });
        var told = await reader.DescribeAsync(new MediaSource(bytes.Length, from =>
        {
            asked.Add(from);
            return Chunks(bytes[(int)from..]).Select(chunk =>
            {
                pulled += chunk.Length;
                return chunk;
            });
        }), default);
        return (told, asked, pulled);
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