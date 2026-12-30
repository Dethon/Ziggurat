using System.Net;
using System.Text;
using Domain.DTOs.Voice;
using McpChannelVoice.Services.Tse;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

public class TseExtractorClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            // WaitAsync makes this mock observe cancellation the way a real transport (SocketsHttpHandler)
            // would; respond() itself may be an uncancelable Task.Delay(Timeout.Infinite), simulating a
            // sidecar that never replies. Without this, the deadline/caller-cancellation tests hang forever
            // instead of exercising TseExtractorClient's cancellation handling.
            return await respond(request).WaitAsync(ct);
        }
    }

    private static TseExtractorClient Client(StubHandler handler, int timeoutMs = 5000) =>
        new(new HttpClient(handler), new TseSettings { Endpoint = "http://tse-extractor:9098", TimeoutMs = timeoutMs },
            NullLogger<TseExtractorClient>.Instance);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Wav(params byte[] pcm) =>
        Convert.ToBase64String(WavCodec.Encode([new AudioChunk { Data = pcm, Format = AudioFormat.WyomingStandard }]));

    [Fact]
    public async Task EveryVoice_ComesBackUnderItsSpeaker()
    {
        var handler = new StubHandler(_ => Task.FromResult(Json(
            $$"""{"voices":[{"speaker":"fran","levelDb":-2.5,"audio":"{{Wav(1, 2)}}"},{"speaker":"bob","levelDb":-20,"audio":"{{Wav(3, 4)}}"}]}""")));

        var reply = await Client(handler).ExtractAsync([1, 2], "kitchen 01", CancellationToken.None);

        reply.Failure.ShouldBeNull();
        reply.Voices.Select(v => v.Speaker).ShouldBe(["fran", "bob"]);
        reply.Voices.Select(v => v.Audio.Data.ToArray()).ShouldBe([[1, 2], [3, 4]]);
        reply.Voices.Select(v => v.LevelDb).ShouldBe([-2.5, -20]);
        // Which satellite asks: its next question ends the one before it.
        handler.LastRequest!.RequestUri!.AbsoluteUri.ShouldBe("http://tse-extractor:9098/extract?satellite=kitchen%2001");
        handler.LastRequest.Method.ShouldBe(HttpMethod.Post);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "rejected")]
    [InlineData(HttpStatusCode.Conflict, "rejected")]
    [InlineData(HttpStatusCode.InternalServerError, "unavailable")]
    public async Task ARefusal_IsNoVoices_AndSaysWhich(HttpStatusCode status, string failure)
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(status)));

        var reply = await Client(handler).ExtractAsync([1], "kitchen-01", CancellationToken.None);

        reply.Voices.ShouldBeEmpty();
        reply.Failure.ShouldBe(failure);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"voices":[]}""")]
    [InlineData("""{"voices":[{"speaker":"fran","audio":"AAAA"}]}""")]
    [InlineData("""{"voices":[{"speaker":"fran","audio":"not base64"}]}""")]
    public async Task AnAnswerThatIsNoVoices_IsMalformed(string body)
    {
        var handler = new StubHandler(_ => Task.FromResult(Json(body)));

        var reply = await Client(handler).ExtractAsync([1], "kitchen-01", CancellationToken.None);

        reply.Voices.ShouldBeEmpty();
        reply.Failure.ShouldBe("malformed");
    }

    [Fact]
    public async Task NoAnswerInTime_IsUnavailable()
    {
        var handler = new StubHandler(async _ =>
        {
            await Task.Delay(Timeout.Infinite);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var reply = await Client(handler, timeoutMs: 50).ExtractAsync([1], "kitchen-01", CancellationToken.None);

        reply.Voices.ShouldBeEmpty();
        reply.Failure.ShouldBe("unavailable");
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        var handler = new StubHandler(async _ =>
        {
            await Task.Delay(Timeout.Infinite);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cts = new CancellationTokenSource(50);
        await Should.ThrowAsync<OperationCanceledException>(
            () => Client(handler).ExtractAsync([1], "kitchen-01", cts.Token));
    }
}