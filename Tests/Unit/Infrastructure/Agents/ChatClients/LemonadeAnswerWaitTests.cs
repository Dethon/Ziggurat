using System.Net;
using System.Text;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// How long a turn waits on the box is the client's own wait, the one it was built with: a local model
// prefills a long prompt for minutes before it says anything, and the SDK's hundred seconds - the HTTP
// client's for the headers, the pipeline's for the headers and then each read - ended such a turn while
// the box was still working on it. Driven with a short wait so the tests need not outlast a long one.
public sealed class LemonadeAnswerWaitTests
{
    private const string Address = "http://box.test:13305/api/v1";
    private const string Model = "lemonade/Qwen3.8-27B-GGUF-UD-Q4_K_XL";

    [Fact]
    public async Task ABoxSlowerThanTheWait_ToAnswerAtAll_FailsTheTurnByName()
    {
        using var client = Client(new SlowBox(headersAfter: Timeout.InfiniteTimeSpan), TimeSpan.FromMilliseconds(200));

        var error = await Should.ThrowAsync<LemonadeChatHostException>(() => AskAsync(client));

        error.Message.ShouldContain(Address);
    }

    // Both pauses outlast the wait the test above fails on, and neither ends this turn: the wait is the
    // one the client was built with.
    [Fact]
    public async Task ABoxSlowerThanAShortWait_ButInsideItsOwn_IsWaitedFor()
    {
        var pause = TimeSpan.FromMilliseconds(600);
        using var client = Client(new SlowBox(headersAfter: pause, stallAfterFirstEvent: pause), TimeSpan.FromMinutes(5));

        var updates = await AskAsync(client);

        updates.ToChatResponse().Text.ShouldBe("ok");
    }

    // What the box does while it loads a model or prefills: headers at once, then a keep-alive comment
    // every so often and no event until the first word. The comments are read past in one read of the
    // stream (ErrorEventGuardStream), and the pipeline's wait is on each read: this, not late headers,
    // is what ended prod's turns at a hundred seconds with the box still pinging.
    [Fact]
    public async Task ABoxThatOnlyPings_IsWaitedOnForItsFirstWord_AsLongAsTheWaitAndNoLonger()
    {
        var pinging = TimeSpan.FromMilliseconds(1500);
        using var patient = Client(new PingingBox(pinging), TimeSpan.FromMinutes(5));
        using var hurried = Client(new PingingBox(pinging), TimeSpan.FromMilliseconds(300));

        (await AskAsync(patient)).ToChatResponse().Text.ShouldBe("ok");
        (await Should.ThrowAsync<LemonadeChatHostException>(() => AskAsync(hurried))).Message.ShouldContain(Address);
    }

    private sealed class PingingBox(TimeSpan pingsFor) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pings = string.Concat(Enumerable.Repeat(": ping\n\n", 15));
            var body = Encoding.UTF8.GetBytes(pings + LemonadeResponsesSseHandler.Sse.ReplaceLineEndings("\n"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DrippingStream(body, pings.Length, pingsFor / 15))
                {
                    Headers = { { "Content-Type", "text/event-stream" } }
                }
            });
        }
    }

    // The first bytes one comment at a time with a pause before each, the rest at once.
    private sealed class DrippingStream(byte[] answer, int dripped, TimeSpan pause) : MemoryStream(answer)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= dripped)
            {
                return await base.ReadAsync(buffer, cancellationToken);
            }

            await Task.Delay(pause, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 8)], cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private static LemonadeChatClient Client(HttpMessageHandler box, TimeSpan answerWithin) =>
        new(new LemonadeChatHostOptions { ApiUrl = Address }, transportHandler: box, answerWithin: answerWithin);

    private static Task<List<ChatResponseUpdate>> AskAsync(LemonadeChatClient client) =>
        client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { ModelId = Model })
            .ToListAsync().AsTask();

    private sealed class SlowBox(TimeSpan? headersAfter = null, TimeSpan? stallAfterFirstEvent = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(headersAfter ?? TimeSpan.Zero, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new PausingStream(
                    Encoding.UTF8.GetBytes(LemonadeResponsesSseHandler.Sse.ReplaceLineEndings("\n")), stallAfterFirstEvent))
                {
                    Headers = { { "Content-Type", "text/event-stream" } }
                }
            };
        }
    }

    // The answer, with a silence after its first event.
    private sealed class PausingStream(byte[] answer, TimeSpan? pause) : Stream
    {
        private readonly int _firstEventEnd = answer.AsSpan().IndexOf("\n\n"u8) + 2;
        private int _at;
        private bool _paused;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at == _firstEventEnd && pause is { } silence && !_paused)
            {
                _paused = true;
                await Task.Delay(silence, cancellationToken);
            }

            var until = _at < _firstEventEnd ? _firstEventEnd : answer.Length;
            var count = Math.Min(buffer.Length, until - _at);
            answer.AsSpan(_at, count).CopyTo(buffer.Span);
            _at += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}