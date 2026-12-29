using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Household;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

// One conversation's line to OpenAI on its household's plan: a WebSocket on which each request says only
// what is new since the last answer, as Codex asks ("WebSocket mode", 2026-12; probed on a plan
// 2026-12-23). Over HTTP every round uploads the whole conversation, pictures and all, and waits for it.
//
// OpenAI holds the last answer and what it read for as long as the line is open, and nowhere else, since
// nothing is stored. So a request is carried on from it only where it begins, item for item, with what
// that answer read and said, and asks for it the same way; any other — a picture left view, a summary
// took a stretch's place, the line was lost — is sent whole, and is what the next one is carried on from.
//
// Nothing on the line says which request an event answers, so a line is kept only past an answer that came to
// its end. One that failed may be told of twice, as an error and as a failed answer: left there, the second is
// the next request's answer, that one's is the next one's, and so on for as long as the line is open. By every
// sign in the log that is how a summary written for the host became a turn's reply on prod (2026-12-29).
//
// Null for an answer is "ask without me": the plan's HTTP route takes the same request, and pays the same.
internal sealed class ChatGptPlanSocket(ChatGptPlanSessions sessions, string sessionId, HttpMessageHandler transport, HeldMedia media)
    : IDisposable
{
    private const string LongestMessageHeader = "x-codex-websocket-max-message-bytes";
    private const string AnswerNotHeld = "previous_response_not_found";
    private const string LineTooOld = "websocket_connection_limit_reached";

    // OpenAI closes a line an hour old, in the middle of an answer or not.
    private static readonly TimeSpan _longestLife = TimeSpan.FromMinutes(50);
    private static readonly TimeSpan _opensWithin = TimeSpan.FromSeconds(10);

    // One answer at a time: held from the asking until the answer's end, or its reader's.
    private readonly SemaphoreSlim _free = new(1, 1);
    private readonly HttpMessageInvoker _opener = new(transport, disposeHandler: false);
    private Line? _line;
    private Answered? _last;
    private ITimer? _idle;
    private volatile bool _disposed;

    public async Task<HttpResponseMessage?> AskAsync(PlanRequest request, ChatGptPlanToken token, CancellationToken ct)
    {
        if (!sessions.TakesSockets(token.Connection) || !_free.Wait(0, CancellationToken.None))
        {
            return null;
        }

        var answering = false;
        try
        {
            _idle?.Dispose();
            var response = await AnswerAsync(request, token, ct);
            answering = response is { IsSuccessStatusCode: true };
            return response;
        }
        finally
        {
            if (!answering)
            {
                Free();
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _idle?.Dispose();
        HangUp();
    }

    private async Task<HttpResponseMessage?> AnswerAsync(PlanRequest request, ChatGptPlanToken token, CancellationToken ct)
    {
        var asking = new Asking(SettingsOf(request.Body), [.. request.Held.Select(Said)]);
        while (true)
        {
            var kept = _line is { } open && open.Connection == token.Connection && sessions.Now - open.OpenedAt < _longestLife;
            if (!kept)
            {
                HangUp();
                if (await OpenAsync(token, ct) is { } refused)
                {
                    return refused == HttpStatusCode.Unauthorized ? new HttpResponseMessage(refused) : null;
                }
            }

            var line = _line!;
            var (after, from) = CarriedOn(asking);
            var text = TextOf(request, after, from);
            // Taken as said only once it is answered.
            _last = null;
            if (media.LengthOf(text) > line.LongestMessage)
            {
                return null;
            }

            var first = await AskedAsync(line, text, ct);
            var gone = first is null || ChatGptPlanWire.Read(first).Failed?.Code is AnswerNotHeld or LineTooOld;
            if (!gone)
            {
                return Response(line, asking, first!);
            }

            // Lost between two requests, which is what a line is when nobody spoke on it: another, once.
            HangUp();
            if (!kept)
            {
                LeaveAlone(token.Connection, "it was closed before anything was answered");
                return null;
            }
        }
    }

    // Null once it is open; otherwise the status it was refused with, zero where nobody answered.
    private async Task<HttpStatusCode?> OpenAsync(ChatGptPlanToken token, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token.AccessToken}");
        socket.Options.SetRequestHeader(ChatGptPlanWire.SessionHeader, ChatGptPlanWire.CacheKeyOf(sessionId));
        socket.Options.CollectHttpResponseDetails = true;
        // What the HTTP route's bodies already are, and what OpenAI asks of a large one there. What it warns of
        // is a secret packed beside somebody else's words; the only secret here is a header.
        socket.Options.DangerousDeflateOptions = new WebSocketDeflateOptions();
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct);
        opening.CancelAfter(_opensWithin);
        try
        {
            await socket.ConnectAsync(sessions.SocketUrl, _opener, opening.Token);
            _line = new Line(socket, token.Connection, sessions.Now, LongestMessageOf(socket));
            socket.HttpResponseHeaders = null;
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is WebSocketException or HttpRequestException or OperationCanceledException)
        {
            var refused = socket.HttpStatusCode;
            socket.Dispose();
            if (refused != HttpStatusCode.Unauthorized)
            {
                LeaveAlone(token.Connection, refused == 0 ? ex.GetType().Name : $"{(int)refused}");
            }

            return refused;
        }
    }

    private static long LongestMessageOf(ClientWebSocket socket) =>
        socket.HttpResponseHeaders?.TryGetValue(LongestMessageHeader, out var said) == true && long.TryParse(said.FirstOrDefault(), out var longest)
            ? longest
            : long.MaxValue;

    private void LeaveAlone(string connection, string why)
    {
        sessions.LeaveSockets(connection);
        sessions.Logger?.LogWarning(
            "OpenAI gave a ChatGPT plan no socket ({Reason}): its conversations are sent whole for the next {Minutes} minutes",
            why, ChatGptPlanSessions.SocketsLeftFor.TotalMinutes);
    }

    // The first thing said of a request, or null where the line was gone.
    private async Task<string?> AskedAsync(Line line, string text, CancellationToken ct)
    {
        try
        {
            await line.SayAsync(text, media, ct);
            return await line.HearAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is WebSocketException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    // A refusal is said as an event with the status HTTP would have given it, and read as that.
    private HttpResponseMessage Response(Line line, Asking asking, string first)
    {
        using var parsed = JsonDocument.Parse(first);
        if (parsed.RootElement.TryGetProperty("status", out var said) && said.TryGetInt32(out var status) && status is >= 400 and < 600)
        {
            HangUp();
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(first, Encoding.UTF8, "application/json") };
        }

        var content = new StreamContent(new Answer(this, line, asking, first));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    // The answer this request goes on from and the first of its items said after it, or none and all of them.
    private (string? After, int From) CarriedOn(Asking asking)
    {
        if (_last is not { } last)
        {
            return (null, 0);
        }

        var from = 0;
        foreach (var (item, index) in last.Items.Select((item, index) => (item, index)))
        {
            while (from < asking.Items.Count && asking.Items[from] is null)
            {
                from++;
            }

            if (from == asking.Items.Count || asking.Items[from] != item)
            {
                return whole($"what was item {index + 1} of {last.Items.Count} is not there any more");
            }

            from++;
        }

        return last.Settings != asking.Settings ? whole("it is asked another way")
            : from == asking.Items.Count ? whole("it says nothing new")
            : (last.Id, from);

        // Each is a whole upload and a cached prompt missed, so what makes them is said.
        (string?, int) whole(string why)
        {
            sessions.Logger?.LogInformation("Conversation {Conversation} is sent whole to its ChatGPT plan: {Reason}", sessionId, why);
            return (null, 0);
        }
    }

    private static string TextOf(PlanRequest request, string? after, int from)
    {
        var message = new JsonObject { ["type"] = "response.create" };
        foreach (var (field, value) in request.Body.Where(field => field.Key != "input"))
        {
            message[field] = value?.DeepClone();
        }

        if (after is not null)
        {
            message["previous_response_id"] = after;
        }

        message["input"] = new JsonArray([.. request.Held.Skip(from).Concat(request.SaidLast).Select(item => item.DeepClone())]);
        return message.ToJsonString();
    }

    private static string SettingsOf(JsonObject body) =>
        new JsonObject(body.Where(field => field.Key != "input").Select(field => KeyValuePair.Create(field.Key, field.Value?.DeepClone())))
            .ToJsonString();

    // An item as one line of what was said, the same whether OpenAI wrote it or the agent wrote it back; null
    // where it is nothing a request would carry.
    private static string? Said(JsonNode item) =>
        ChatGptPlanWire.SaidOf(item) is { } said ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(said))) : null;

    private void HangUp()
    {
        _last = null;
        Interlocked.Exchange(ref _line, null)?.Dispose();
    }

    private void Free()
    {
        if (_line is not null && !_disposed)
        {
            _idle = sessions.After(sessions.SocketIdle, () =>
            {
                if (_free.Wait(0))
                {
                    HangUp();
                    _free.Release();
                }
            });
        }

        _free.Release();
        // Disposed while an answer was on its way.
        if (_disposed)
        {
            Dispose();
        }
    }

    private sealed record Asking(string Settings, IReadOnlyList<string?> Items);

    // The last answer: its id, how it was asked for, and everything it read and said.
    private sealed record Answered(string Id, string Settings, IReadOnlyList<string> Items);

    private sealed class Line(ClientWebSocket socket, string connection, DateTimeOffset openedAt, long longestMessage) : IDisposable
    {
        private readonly ArrayBufferWriter<byte> _heard = new();

        public string Connection => connection;
        public DateTimeOffset OpenedAt => openedAt;
        public long LongestMessage => longestMessage;

        public async Task SayAsync(string text, HeldMedia media, CancellationToken ct)
        {
            await media.WriteAsync(text, piece => socket.SendAsync(piece, WebSocketMessageType.Text, endOfMessage: false, ct));
            await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, endOfMessage: true, ct);
        }

        // One event, or null once the other end has closed.
        public async Task<string?> HearAsync(CancellationToken ct)
        {
            _heard.ResetWrittenCount();
            while (true)
            {
                var read = await socket.ReceiveAsync(_heard.GetMemory(16 * 1024), ct);
                if (read.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                _heard.Advance(read.Count);
                if (read.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(_heard.WrittenSpan);
                }
            }
        }

        // Closed at once and not by agreement: an answer nobody reads any more is written until its line ends.
        public void Dispose()
        {
            socket.Abort();
            socket.Dispose();
        }
    }

    // The answer as the HTTP route would have streamed it, an event for each read. Read to its end, it is what the
    // next request goes on from; left before, its line goes with it.
    private sealed class Answer(ChatGptPlanSocket owner, Line line, Asking asking, string opening) : Stream
    {
        private readonly List<(int Index, JsonNode Item)> _said = [];
        private string? _first = opening;
        private ReadOnlyMemory<byte> _ready;
        private bool _ended;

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
            while (_ready.IsEmpty && !_ended)
            {
                var said = _first ?? await HeardAsync(cancellationToken);
                _first = null;
                Take(said);
            }

            var count = Math.Min(buffer.Length, _ready.Length);
            _ready[..count].CopyTo(buffer);
            _ready = _ready[count..];
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_ended)
            {
                _ended = true;
                owner.HangUp();
                owner.Free();
            }

            base.Dispose(disposing);
        }

        // Broken off as a dropped HTTP answer is, for whoever reads it to say so.
        private async Task<string> HeardAsync(CancellationToken ct)
        {
            try
            {
                return await line.HearAsync(ct) ?? throw new HttpIOException(HttpRequestError.ResponseEnded, "OpenAI closed the socket in the middle of an answer.");
            }
            catch (WebSocketException ex)
            {
                throw new HttpIOException(HttpRequestError.ResponseEnded, "The socket to OpenAI was lost in the middle of an answer.", ex);
            }
        }

        private void Take(string said)
        {
            var read = JsonNode.Parse(said);
            var type = read?["type"]?.GetValue<string>() ?? "";
            if (type != "error" && !type.StartsWith("response.", StringComparison.Ordinal))
            {
                return;
            }

            _ready = Encoding.UTF8.GetBytes($"data: {said.ReplaceLineEndings(" ")}\n\n");
            if (type == "response.output_item.done" && read!["item"] is { } item)
            {
                _said.Add((read["output_index"]?.GetValue<int>() ?? _said.Count, item));
            }

            if (type is not ("error" or "response.failed" or "response.incomplete" or "response.completed"))
            {
                return;
            }

            var id = read!["response"]?["id"]?.GetValue<string>();
            if (type == "response.completed" && id is not null)
            {
                owner._last = new Answered(id, asking.Settings,
                    [.. asking.Items.OfType<string>(), .. _said.OrderBy(s => s.Index).Select(s => Said(s.Item)).OfType<string>()]);
            }
            else
            {
                owner.HangUp();
            }

            _ended = true;
            owner.Free();
        }
    }
}