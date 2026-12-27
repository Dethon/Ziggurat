using System.Net;
using System.Text.Json.Nodes;
using Domain.DTOs.Voice;
using Infrastructure.Clients.Speech;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.McpChannelVoice;

namespace Tests.Unit.Infrastructure.Clients.Speech;

public class OpenAiTextToSpeechTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public string? LastBody { get; private set; }
        public Uri? LastUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            LastUri = request.RequestUri;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return respond(request);
        }
    }

    // Serves one scripted byte[] segment per Read call so the test controls exactly how the
    // PCM body is sliced across reads (including mid-sample splits).
    private sealed class ScriptedStream(IReadOnlyList<byte[]> segments) : Stream
    {
        private int _next;

        public bool Exhausted => _next >= segments.Count;

        public override int Read(Span<byte> destination)
        {
            if (_next >= segments.Count)
            {
                return 0;
            }
            var segment = segments[_next++];
            segment.CopyTo(destination);
            return segment.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromResult(Read(buffer.Span));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Ramp24k(int samples) =>
        Enumerable.Range(0, samples)
            .SelectMany(i =>
            {
                var value = (short)(i * 37 - 4000);
                return new[] { (byte)(value & 0xFF), (byte)((value >> 8) & 0xFF) };
            })
            .ToArray();

    private static OpenAiTextToSpeech Sut(HttpMessageHandler handler, OpenAiTtsConfig? config = null, TimeProvider? time = null) =>
        new(
            new StubClientFactory(handler),
            config ?? new OpenAiTtsConfig(),
            time ?? TimeProvider.System,
            NullLogger<OpenAiTextToSpeech>.Instance);

    // A server that takes the connection and stops: before its answer, or part way through the audio.
    private sealed class HangingHandler(byte[]? audioFirst) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (audioFirst is null)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream(audioFirst!)) };
        }
    }

    private sealed class HangingStream(byte[] first) : MemoryStream(first)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (await base.ReadAsync(buffer, ct) is > 0 and var read)
            {
                return read;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        }
    }

    // Nothing else ends it: the client has no timeout of its own, since a long reply outlives any, and a
    // synthesis nobody ends holds every later reply of its satellite.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SynthesizeAsync_AServerThatStopsAnswering_FailsOnceItHasBeenSilentTooLong(bool partWayThrough)
    {
        var time = new ArmedClock();
        var sut = Sut(new HangingHandler(partWayThrough ? Ramp24k(400) : null), time: time);

        var said = Task.Run(async () =>
        {
            await foreach (var _ in sut.SynthesizeAsync("hola", new SynthesisOptions(), CancellationToken.None))
            {
            }
        });
        // Each wait on the server is timed on its own: partway through, the one that hangs is the third, after its
        // answer and its audio.
        await time.WaitUntilArmedAsync(OpenAiTextToSpeech.Silence, previously: partWayThrough ? 2 : 0);
        time.Advance(OpenAiTextToSpeech.Silence - TimeSpan.FromSeconds(1));
        await Eventually.Settle();
        said.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        await Should.ThrowAsync<TimeoutException>(() => said).WaitAsync(TimeSpan.FromSeconds(10));
    }

    // Its audio is asked for as it is played, so a listener that takes its time is no silence of the server's.
    [Fact]
    public async Task SynthesizeAsync_AListenerThatTakesItsTime_IsNotTheServersSilence()
    {
        var time = new ArmedClock();
        var pcm = Ramp24k(400);
        var sut = Sut(new StubHandler(_ => PcmResponse(new ScriptedStream([pcm[..400], pcm[400..]]))), time: time);
        await using var chunks = sut
            .SynthesizeAsync("hola", new SynthesisOptions(), CancellationToken.None).GetAsyncEnumerator();

        (await chunks.MoveNextAsync()).ShouldBeTrue();
        time.Advance(OpenAiTextToSpeech.Silence * 2);

        (await chunks.MoveNextAsync()).ShouldBeTrue();
    }

    private static HttpResponseMessage PcmResponse(ScriptedStream stream) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(stream) };

    [Fact]
    public async Task SynthesizeAsync_ChunkedPcmWithOddSplits_YieldsResampledAudioMatchingWholeBuffer()
    {
        var pcm = Ramp24k(400); // 800 bytes
        // Odd split: first segment ends mid-sample; the odd-byte carry must reassemble it.
        var stream = new ScriptedStream([pcm[..301], pcm[301..]]);
        var sut = Sut(new StubHandler(_ => PcmResponse(stream)));

        var collected = new List<byte>();
        var formats = new List<AudioFormat>();
        await foreach (var chunk in sut.SynthesizeAsync("hola", new SynthesisOptions(), CancellationToken.None))
        {
            collected.AddRange(chunk.Data.ToArray());
            formats.Add(chunk.Format);
        }

        var expected = new PcmStreamResampler(24000, 22050).Process(pcm);
        collected.ToArray().ShouldBe(expected);
        formats.ShouldAllBe(f => f.SampleRateHz == 22050 && f.SampleWidthBytes == 2 && f.Channels == 1);
    }

    [Fact]
    public async Task SynthesizeAsync_FirstChunk_ArrivesBeforeBodyCompletes()
    {
        var pcm = Ramp24k(400);
        var stream = new ScriptedStream([pcm[..300], pcm[300..600], pcm[600..]]);
        var sut = Sut(new StubHandler(_ => PcmResponse(stream)));

        await using var enumerator = sut
            .SynthesizeAsync("hola", new SynthesisOptions(), CancellationToken.None)
            .GetAsyncEnumerator();

        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        // Streaming proof: audio was yielded while later segments were still unserved.
        stream.Exhausted.ShouldBeFalse();
    }

    [Fact]
    public async Task SynthesizeAsync_SendsOpenAiSpeechRequest()
    {
        var handler = new StubHandler(_ => PcmResponse(new ScriptedStream([Ramp24k(160)])));
        var sut = Sut(handler, new OpenAiTtsConfig { Voice = "ef_dora", Speed = 1.0 });

        await foreach (var _ in sut.SynthesizeAsync("hola mundo", new SynthesisOptions(), CancellationToken.None))
        {
        }

        handler.LastUri!.ToString().ShouldBe("http://lemonade-speech:13305/v1/audio/speech");
        var body = JsonNode.Parse(handler.LastBody!)!.AsObject();
        body["model"]!.GetValue<string>().ShouldBe("kokoro-v1");
        body["input"]!.GetValue<string>().ShouldBe("hola mundo");
        body["voice"]!.GetValue<string>().ShouldBe("ef_dora");
        body["speed"]!.GetValue<double>().ShouldBe(1.0);
        body["response_format"]!.GetValue<string>().ShouldBe("pcm");
        body["stream_format"]!.GetValue<string>().ShouldBe("audio");
    }

    [Fact]
    public async Task SynthesizeAsync_OptionsVoice_OverridesConfigVoice()
    {
        var handler = new StubHandler(_ => PcmResponse(new ScriptedStream([Ramp24k(160)])));
        var sut = Sut(handler, new OpenAiTtsConfig { Voice = "ef_dora" });

        await foreach (var _ in sut.SynthesizeAsync(
            "hola", new SynthesisOptions { Voice = "em_alex" }, CancellationToken.None))
        {
        }

        JsonNode.Parse(handler.LastBody!)!["voice"]!.GetValue<string>().ShouldBe("em_alex");
    }

    [Fact]
    public async Task SynthesizeAsync_EmptyPcmBody_ThrowsInsteadOfSilentSuccess()
    {
        var sut = Sut(new StubHandler(_ => PcmResponse(new ScriptedStream([]))));

        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in sut.SynthesizeAsync("hola", new SynthesisOptions(), CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    public async Task SynthesizeAsync_Non2xx_ThrowsBeforeYieldingAudio()
    {
        var sut = Sut(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("boom")
        }));

        await Should.ThrowAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in sut.SynthesizeAsync("hola", new SynthesisOptions(), CancellationToken.None))
            {
            }
        });
    }
}