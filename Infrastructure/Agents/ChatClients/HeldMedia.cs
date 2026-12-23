using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// The bytes of the pictures, clips and documents a client's requests carry, kept out of the request until
// it is on its way. A request is written as text by the adapter, parsed, reworked and written again on the
// way out, and with its pictures in it each of those was a copy of them all: 32 MB of pictures took over a
// gigabyte to send. So each stands in the request by a name, and is written in its place as the request
// goes out (WriteAsync), from the one copy there is.
//
// The name is what the bytes hash to, so the same picture reads the same in every request, and it goes
// where the bytes went, as they did: base64 of a few characters where there were megabytes. Whatever shape a
// part takes (a data URL, an audio part's data, a file's), only the base64 is changed for the other.
internal sealed class HeldMedia
{
    // Twelve characters, then thirty-two of the hash, then one: a multiple of three, so its base64 is
    // sixty characters that end in no padding and begin the same in every name.
    private const string Marker = "held-media::";
    private const string End = ":";
    private const int HashBytes = 16;
    private const int NameLength = 60;
    private const int Chunk = 96 * 1024;

    private static readonly string _marked = Convert.ToBase64String(Encoding.ASCII.GetBytes(Marker));

    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, ReadOnlyMemory<byte>>> _held = new();

    // What one ask of the client sends, for as long as it may be sent again.
    public Request Begin() => new(this);

    private ReadOnlyMemory<byte>? Find(string name) =>
        _held.Values.Select(held => held.TryGetValue(name, out var bytes) ? bytes : (ReadOnlyMemory<byte>?)null)
            .FirstOrDefault(bytes => bytes is not null);

    // How many are named in a request's text, and what they weigh.
    public (int Count, long Bytes) WeightIn(string text)
    {
        var named = PiecesOf(text).Select(piece => piece.Media).OfType<ReadOnlyMemory<byte>>().ToList();
        return (named.Count, named.Sum(bytes => (long)bytes.Length));
    }

    public long LengthOf(string text) => PiecesOf(text).Sum(piece => piece.Media is { } bytes
        ? Base64.GetMaxEncodedToUtf8Length(bytes.Length)
        : (long)Encoding.UTF8.GetByteCount(piece.Text.Span));

    public HttpContent AsContent(string text) => new Filled(this, text);

    // The request as it is sent, a piece at a time: each is the writer's only until it returns.
    public async Task WriteAsync(string text, Func<ReadOnlyMemory<byte>, ValueTask> write)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Chunk * 4);
        try
        {
            foreach (var (said, media) in PiecesOf(text))
            {
                // Said in whole characters: one of two halves is never cut between two writes.
                for (var rest = said; !rest.IsEmpty;)
                {
                    var take = Math.Min(rest.Length, Chunk);
                    take -= take < rest.Length && char.IsHighSurrogate(rest.Span[take - 1]) ? 1 : 0;
                    await write(buffer.AsMemory(0, Encoding.UTF8.GetBytes(rest.Span[..take], buffer)));
                    rest = rest[take..];
                }

                // And in threes, so no piece but the last is padded.
                for (var rest = media ?? default; !rest.IsEmpty;)
                {
                    var take = Math.Min(rest.Length, Chunk * 3);
                    Base64.EncodeToUtf8(rest.Span[..take], buffer, out _, out var written, isFinalBlock: take == rest.Length);
                    await write(buffer.AsMemory(0, written));
                    rest = rest[take..];
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // The text between the names, and the bytes each stands for. One nobody holds is text like any other.
    private IEnumerable<(ReadOnlyMemory<char> Text, ReadOnlyMemory<byte>? Media)> PiecesOf(string text)
    {
        var said = 0;
        for (var at = text.IndexOf(_marked, StringComparison.Ordinal); at >= 0; at = text.IndexOf(_marked, at, StringComparison.Ordinal))
        {
            if (at + NameLength > text.Length || Find(text.Substring(at, NameLength)) is not { } bytes)
            {
                at += _marked.Length;
                continue;
            }

            yield return (text.AsMemory(said, at - said), null);
            yield return (default, bytes);
            said = at += NameLength;
        }

        yield return (text.AsMemory(said), null);
    }

    public sealed class Request : IDisposable
    {
        private readonly HeldMedia _media;
        private readonly Guid _id = Guid.NewGuid();
        private readonly ConcurrentDictionary<string, ReadOnlyMemory<byte>> _bytes = new(StringComparer.Ordinal);

        internal Request(HeldMedia media)
        {
            _media = media;
            media._held[_id] = _bytes;
        }

        // The messages with each picture, clip and document in them named, wherever it sits: in what a
        // person sent, or in a tool's answer.
        public IReadOnlyList<ChatMessage> Named(IReadOnlyList<ChatMessage> messages) =>
            [.. messages.Select(message => message.Contents.Any(Carries) ? Named(message) : message)];

        public void Dispose() => _media._held.TryRemove(_id, out _);

        private static bool Carries(AIContent content) =>
            content is DataContent || (content is FunctionResultContent { Result: IEnumerable<AIContent> parts } && parts.Any(p => p is DataContent));

        private ChatMessage Named(ChatMessage message)
        {
            var copy = message.Clone();
            copy.Contents =
            [
                .. message.Contents.Select(content => content switch
                {
                    DataContent data => Named(data),
                    FunctionResultContent { Result: IEnumerable<AIContent> parts } result when Carries(result) =>
                        new FunctionResultContent(result.CallId, parts.Select(p => p is DataContent data ? Named(data) : p).ToList()),
                    _ => content
                })
            ];
            return copy;
        }

        private DataContent Named(DataContent data)
        {
            var name = Encoding.ASCII.GetBytes(Marker + Convert.ToHexString(SHA256.HashData(data.Data.Span).AsSpan(0, HashBytes)) + End);
            _bytes[Convert.ToBase64String(name)] = data.Data;
            return new DataContent(name, data.MediaType) { Name = data.Name, AdditionalProperties = data.AdditionalProperties };
        }
    }

    private sealed class Filled : HttpContent
    {
        private readonly HeldMedia _media;
        private readonly string _text;

        public Filled(HeldMedia media, string text)
        {
            _media = media;
            _text = text;
            Headers.ContentType = new MediaTypeHeaderValue("application/json", "utf-8");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            _media.WriteAsync(_text, piece => stream.WriteAsync(piece, cancellationToken));

        protected override bool TryComputeLength(out long length)
        {
            length = _media.LengthOf(_text);
            return true;
        }
    }
}