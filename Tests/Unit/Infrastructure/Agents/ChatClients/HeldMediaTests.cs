using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Agents;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// The bytes of what a request carries, kept out of its text until it is on its way: each place they go
// holds them whole, and nothing else in the request is touched.
public sealed class HeldMediaTests
{
    // Every three of them are written with a '+' or a '/', which JSON's own writer escapes.
    private static readonly byte[] _picture = [.. Enumerable.Repeat(new byte[] { 0xfb, 0xff, 0xfe }, 40_000).SelectMany(b => b), 1];
    private static readonly byte[] _recording = [.. Enumerable.Range(0, 5_000).Select(i => (byte)i)];
    private static readonly byte[] _document = [.. "%PDF-1.7 "u8, .. Enumerable.Range(0, 5_001).Select(i => (byte)(i * 7))];

    private readonly Wire _wire = new();

    [Fact]
    public async Task EveryPictureClipAndDocument_IsOnTheWireWhole()
    {
        await AskAsync(
            new ChatMessage(ChatRole.User, [new TextContent("look"), new DataContent(_picture, "image/png")]),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call_1", "read", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool,
            [
                new FunctionResultContent("call_1", new List<AIContent>
                {
                    new TextContent("read"),
                    new DataContent(_picture, "image/png"),
                    ReadClips.Clip(_recording, "audio/mpeg", "/note.m4a", 10),
                    ReadClips.Document(_document, "bill.pdf", "/bill.pdf", 2)
                })
            ]));

        var body = JsonNode.Parse(_wire.Body)!;
        string[] pictures =
        [
            .. body["input"]!.AsArray().SelectMany(item => (item!["content"] ?? item["output"]) as JsonArray ?? [])
                .Where(part => part!["type"]!.GetValue<string>() == "input_image").Select(part => part!["image_url"]!.GetValue<string>())
        ];
        pictures.ShouldBe(Enumerable.Repeat($"data:image/png;base64,{Convert.ToBase64String(_picture)}", 2));
        var after = body["input"]!.AsArray()[^1]!["content"]!.AsArray();
        after.Single(p => p!["type"]!.GetValue<string>() == "input_audio")!["input_audio"]!["data"]!.GetValue<string>()
            .ShouldBe(Convert.ToBase64String(_recording));
        after.Single(p => p!["type"]!.GetValue<string>() == "input_file")!["file_data"]!.GetValue<string>()
            .ShouldBe($"data:application/pdf;base64,{Convert.ToBase64String(_document)}");
    }

    // Said by its length ahead of itself, as a host that takes no chunked body needs, and written plainly:
    // escaped, each '+' was six bytes, and a picture's upload a twelfth longer than it is.
    [Fact]
    public async Task ThePictures_AreWrittenPlainly_AndTheRequestSaysItsLength()
    {
        await AskAsync(new ChatMessage(ChatRole.User, [new TextContent("look, é 😀"), new DataContent(_picture, "image/png")]));

        _wire.Body.ShouldContain(Convert.ToBase64String(_picture));
        _wire.Length.ShouldBe(Encoding.UTF8.GetByteCount(_wire.Body));
        JsonNode.Parse(_wire.Body)!["input"]![0]!["content"]![0]!["text"]!.GetValue<string>().ShouldEndWith("look, é 😀");
    }

    // Only what the request itself holds is ever put into it.
    [Fact]
    public async Task WordsThatReadAsAPicturesName_GoAsTheyWereWritten()
    {
        var words = Convert.ToBase64String(Encoding.UTF8.GetBytes("held-media::0123456789ABCDEF0123456789ABCDEF:"));

        await AskAsync(new ChatMessage(ChatRole.User, [new TextContent(words), new DataContent(_picture, "image/png")]));

        JsonNode.Parse(_wire.Body)!["input"]![0]!["content"]![0]!["text"]!.GetValue<string>().ShouldEndWith(words);
    }

    private async Task AskAsync(params ChatMessage[] messages)
    {
        using var client = new OpenRouterChatClient("https://openrouter.test/api/v1", "key", "openai/gpt-6-luna", transportHandler: _wire);
        await client.GetStreamingResponseAsync(messages).ToListAsync();
    }

    private sealed class Wire : HttpMessageHandler
    {
        public string Body { get; private set; } = "";
        public long? Length { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Length = request.Content!.Headers.ContentLength;
            Body = await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1788300608,\"status\":\"completed\",\"model\":\"m\",\"output\":[]}}\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        }
    }
}