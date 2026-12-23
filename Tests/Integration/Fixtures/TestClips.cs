using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Tests.Integration.Fixtures;

// Short clips made the way a phone's would be, in the containers and codecs phones record, by the
// ffmpeg on this machine — the same tool the Sugary server reads them with, so a test needs nothing
// else. Each is made once on this machine and kept for later runs (ClipCache), named by this ffmpeg's
// version and the clip's recipe. Where ffmpeg is not installed `Missing` says so, and a test skips with
// that reason rather than failing on a machine that cannot make a clip.
public static class TestClips
{
    private static readonly string _directory = Path.Combine(Path.GetTempPath(), "sugary-test-clips");

    private static readonly ConcurrentDictionary<string, Lazy<Task<byte[]>>> _made = new();

    // ffmpeg's first line names its build, so another ffmpeg makes its clips afresh.
    private static readonly Lazy<(string? Version, string? Missing)> _ffmpeg = new(() =>
    {
        try
        {
            using var probe = Process.Start(new ProcessStartInfo("ffmpeg", "-version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            var version = probe.StandardOutput.ReadLine();
            probe.StandardOutput.ReadToEnd();
            probe.WaitForExit();
            return probe.ExitCode == 0 ? (version, null) : (null, "ffmpeg -version failed on this machine");
        }
        catch (Exception e)
        {
            return (null, $"ffmpeg is not installed on this machine ({e.Message}); the Sugary server reads clips with it");
        }
    });

    public static string? Missing => _ffmpeg.Value.Missing;

    private const string Picture = "testsrc2=size=1280x720:rate=30";

    // The same picture at a third of the frames, for the clips whose cases read a shape, a codec or a
    // refusal and never a frame rate: every one is decoded whole by the server under test, in a dozen
    // cases, and thirty frames a second was three times the decoding for the same answer.
    private const string FewFrames = "testsrc2=size=1280x720:rate=10";

    // A phone's ordinary clip: H.264 in MP4, with the sound of the table.
    public static Task<byte[]> WithSound(double seconds = 4) => Make(
        $"h264-sound-{seconds}.mp4",
        "-f", "lavfi", "-i", $"{Picture}:duration={Seconds(seconds)}",
        "-f", "lavfi", "-i", $"sine=frequency=440:duration={Seconds(seconds)}",
        "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");

    public static Task<byte[]> Silent() => Make(
        "h264-silent.mp4",
        "-f", "lavfi", "-i", $"{FewFrames}:duration=3",
        "-c:v", "libx264", "-pix_fmt", "yuv420p");

    // What an iPhone records: HEVC in a QuickTime file, portrait, with sound.
    public static Task<byte[]> HevcPortrait() => Make(
        "hevc-portrait.mov",
        "-f", "lavfi", "-i", "testsrc2=size=720x1280:rate=10:duration=3",
        "-f", "lavfi", "-i", "sine=duration=3",
        "-c:v", "libx265", "-x265-params", "log-level=error", "-tag:v", "hvc1", "-c:a", "aac", "-shortest");

    // What a browser's recorder writes: VP9 and Opus in WebM.
    public static Task<byte[]> WebM() => Make(
        "vp9.webm",
        "-f", "lavfi", "-i", $"{FewFrames}:duration=3",
        "-f", "lavfi", "-i", "sine=duration=3",
        "-c:v", "libvpx-vp9", "-b:v", "1M", "-deadline", "realtime", "-c:a", "libopus", "-shortest");

    // What a browser's recorder writes for sound alone: Opus in WebM, no picture.
    public static Task<byte[]> SoundOnlyWebM(double seconds = 3) => Make(
        $"sound-{seconds}.webm",
        "-f", "lavfi", "-i", $"sine=frequency=440:duration={Seconds(seconds)}", "-c:a", "libopus", "-f", "webm");

    // What a browser's recorder writes while it records: WebM with no length stated anywhere in it.
    public static Task<byte[]> Recorder(double seconds) => Make(
        $"recorder-{seconds}.webm",
        "-f", "lavfi", "-i", $"testsrc2=size=640x360:rate=10:duration={Seconds(seconds)}",
        "-c:v", "libvpx-vp9", "-b:v", "300k", "-deadline", "realtime", "-live", "1", "-f", "webm");

    // A phone held upright stores its picture sideways and a flag saying how to turn it.
    public static async Task<byte[]> Rotated() =>
        await MakeFrom(await Silent(), "rotated.mp4", "-display_rotation", "90", "-i", Input, "-c", "copy");

    // What a browser that records MP4 writes: a piece at a time, each with its own index and no length stated.
    public static async Task<byte[]> Fragmented() =>
        await MakeFrom(await WithSound(), "fragmented.mp4", "-i", Input, "-c", "copy", "-movflags", "frag_every_frame+empty_moov");

    // Small and quick to make, since only its length is under test.
    public static Task<byte[]> Long(double seconds) => Make(
        $"long-{seconds}.mp4",
        "-f", "lavfi", "-i", $"testsrc2=size=320x240:rate=10:duration={Seconds(seconds)}",
        "-c:v", "libx264", "-pix_fmt", "yuv420p");

    // Long, small and with sound: a video somebody left in the sandbox, read a stretch at a time.
    public static Task<byte[]> LongWithSound(double seconds) => Make(
        $"long-sound-{seconds}.mp4",
        "-f", "lavfi", "-i", $"testsrc2=size=854x480:rate=15:duration={Seconds(seconds)}",
        "-f", "lavfi", "-i", $"sine=frequency=440:duration={Seconds(seconds)}",
        "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");

    // Its sound stops long before its picture does, as where a microphone was switched off.
    public static Task<byte[]> SoundThatStops(double seconds, double soundSeconds) => Make(
        $"sound-stops-{seconds}-{soundSeconds}.mp4",
        "-f", "lavfi", "-i", $"testsrc2=size=320x240:rate=10:duration={Seconds(seconds)}",
        "-f", "lavfi", "-i", $"sine=frequency=440:duration={Seconds(soundSeconds)}",
        "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac");

    // What a screen recorder writes: a frame only where something changed, here at 0, 1.3, 5.65 and 6 seconds
    // of eight, each a flat grey lighter than the last.
    public static Task<byte[]> ScreenRecording() => Make(
        "screen.mp4",
        "-f", "lavfi", "-i", "color=c=black:s=320x180:r=20:d=8",
        "-vf", "geq=lum='if(lt(T,1.3),20,if(lt(T,5.65),90,if(lt(T,6),140,220)))':cb=128:cr=128,"
               + "select='eq(n,0)+eq(n,26)+eq(n,113)+eq(n,120)+eq(n,159)'",
        "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p");

    // A recording somebody left in the sandbox, in one of the containers phones, recorders and messengers
    // write: a tone `seconds` long, named by its extension (mp3, m4a, aac, wav, ogg, opus, flac).
    public static Task<byte[]> Recording(string extension, double seconds = 3) => Make(
        $"recording-{seconds}.{extension}",
        ["-f", "lavfi", "-i", $"sine=frequency=440:duration={Seconds(seconds)}", .. AudioCodec(extension)]);

    // A voice note with its album cover: an MP3 whose first stream is a picture.
    public static Task<byte[]> RecordingWithCover() => Make(
        "recording-cover.mp3",
        "-f", "lavfi", "-i", "testsrc2=size=320x320:duration=1", "-f", "lavfi", "-i", "sine=duration=3",
        "-map", "0:v", "-frames:v", "1", "-map", "1:a", "-c:v", "mjpeg", "-c:a", "libmp3lame", "-id3v2_version", "3");

    private static string[] AudioCodec(string extension) => extension switch
    {
        "mp3" => ["-c:a", "libmp3lame"],
        "m4a" or "aac" => ["-c:a", "aac"],
        "ogg" => ["-c:a", "libvorbis"],
        "opus" => ["-c:a", "libopus"],
        "au" => ["-c:a", "pcm_s16be"],
        _ => []
    };

    // Eight seconds whose middle is out of focus: sharp, then blurred over `blurred`, then sharp.
    public static (double From, double To) Blurred => (2.5, 5.5);

    public static Task<byte[]> PartlyBlurred() => Make(
        "partly-blurred.mp4",
        "-f", "lavfi", "-i", $"{Picture}:duration=8",
        "-vf", $"boxblur=12:enable='between(t,{Seconds(Blurred.From)},{Seconds(Blurred.To)})'",
        "-c:v", "libx264", "-pix_fmt", "yuv420p");

    // What ffprobe says of a file's streams and length, for asserting on what the server made.
    public static async Task<JsonNode> ProbeAsync(byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sugary-probe-{Guid.NewGuid():N}");
        await File.WriteAllBytesAsync(path, bytes);
        try
        {
            var (output, error, exit) = await RunAsync("ffprobe",
                "-v", "error", "-show_entries", "stream=codec_type,codec_name,width,height:format=duration,format_name",
                "-of", "json", path);
            return exit == 0
                ? JsonNode.Parse(output)!
                : throw new InvalidOperationException($"ffprobe could not read the file: {error}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    // How light a picture is on the whole, 0 to 255, for telling which moment of a clip it is.
    public static async Task<int> ShadeAsync(byte[] picture)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sugary-shade-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(path, picture);
        try
        {
            var (output, error, exit) = await RunAsync("ffmpeg",
                "-v", "error", "-i", path, "-vf", "signalstats,metadata=print:key=lavfi.signalstats.YAVG:file=-", "-f", "null", "-");
            return exit == 0
                ? (int)double.Parse(output[(output.LastIndexOf('=') + 1)..], CultureInfo.InvariantCulture)
                : throw new InvalidOperationException($"ffmpeg could not read the picture: {error}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Stands for the clip a recipe is made from, written beside the clip being made.
    private const string Input = "{input}";

    private static Task<byte[]> Make(string name, params string[] arguments) => MakeFrom(null, name, arguments);

    private static Task<byte[]> MakeFrom(byte[]? input, string name, params string[] arguments) =>
        _made.GetOrAdd(name, _ => new Lazy<Task<byte[]>>(() =>
        {
            var recipe = string.Join('\n', [
                _ffmpeg.Value.Version ?? "", .. arguments,
                input is null ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input))]);
            return ClipCache.GetAsync(_directory, recipe, name, async path =>
            {
                var source = Path.Combine(Path.GetDirectoryName(path)!, "input" + Path.GetExtension(name));
                if (input is not null)
                {
                    await File.WriteAllBytesAsync(source, input);
                }

                var (_, error, exit) = await RunAsync("ffmpeg",
                    ["-v", "error", "-y", .. arguments.Select(a => a == Input ? source : a), path]);
                if (exit != 0)
                {
                    throw new InvalidOperationException($"making the test clip {name} failed: {error}");
                }
            });
        })).Value;

    private static async Task<(string Output, string Error, int Exit)> RunAsync(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true };
        arguments.ToList().ForEach(start.ArgumentList.Add);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (await output, await error, process.ExitCode);
    }

    private static string Seconds(double seconds) => seconds.ToString(CultureInfo.InvariantCulture);
}