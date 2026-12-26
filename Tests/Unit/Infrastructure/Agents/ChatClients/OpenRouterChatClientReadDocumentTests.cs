using System.Text;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// A PDF the model read goes where a read clip goes: Gemini drops a PDF inside a tool result without a
// word, and every model probed reads it in a user-role message straight after the round's results
// (probed 2026-12-05). It is sent whole, so what bounds a request is its pages: past the request's page
// budget, the oldest reads leave view first.
public class OpenRouterChatClientReadDocumentTests
{
    private const string Conversation = "conv-1";
    private const string Scan = "/sandbox/uploads/scan.pdf";
    private const string Lease = "/sandbox/uploads/lease.pdf";
    private const string Note = "/sandbox/uploads/note.m4a";

    private readonly FakeStore _store = new();

    public OpenRouterChatClientReadDocumentTests()
    {
        _store.Put("call-1", Scan, "application/pdf");
        _store.Put("call-2", Lease, "application/pdf");
        _store.Put("call-3", Note, "audio/mpeg");
    }

    [Fact]
    public async Task AModelThatReadsDocuments_IsSentThePdf_InAMessageAfterTheToolResults()
    {
        var input = await SendAsync(TurnThatRead(("call-1", DocumentEnvelope(Scan, pages: 2))));

        var output = Items(input).Single(i => Type(i) == "function_call_output");
        output.ToJsonString().ShouldNotContain("input_file");
        output.ToJsonString().ShouldContain(Scan);
        output.ToJsonString().ShouldContain("after the tool results");

        var after = input[input.IndexOf(output) + 1]!.AsObject();
        after["role"]!.GetValue<string>().ShouldBe("user");
        var parts = after["content"]!.AsArray().OfType<JsonObject>().ToList();
        // The shape every probed model read it in.
        var file = parts.Single(p => Type(p) == "input_file");
        file["file_data"]!.GetValue<string>()
            .ShouldBe($"data:application/pdf;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes("call-1"))}");
        file["filename"]!.GetValue<string>().ShouldBe("scan.pdf");
        Texts(parts).ShouldContain(t => t.Contains("document") && t.Contains(Scan) && t.Contains("2 pages"));
    }

    [Fact]
    public async Task APdfAndARecordingReadInOneRound_FollowBothOutputs_InOneMessage_InOrder()
    {
        var input = await SendAsync(TurnThatRead(
            ("call-1", DocumentEnvelope(Scan, pages: 2)), ("call-3", AudioEnvelope(Note))));

        input.Count.ShouldBe(6);
        var parts = input[^1]!["content"]!.AsArray().OfType<JsonObject>().Select(Type).ToList();
        parts.ShouldBe(["input_text", "input_file", "input_text", "input_audio"]);
    }

    [Fact]
    public async Task AModelThatDoesNotReadDocuments_IsToldThePdfWasNotShown()
    {
        var input = await SendAsync(TurnThatRead(("call-1", DocumentEnvelope(Scan, pages: 2))), acceptsDocuments: false);

        input.Count.ShouldBe(3);
        var output = Items(input).Single(i => Type(i) == "function_call_output").ToJsonString();
        output.ShouldContain("does not read documents");
        input.ToJsonString().ShouldNotContain("input_file");
    }

    [Fact]
    public async Task APdfPastThePageBudget_IsNamedNotShown_AndForgotten_TheNewestKept()
    {
        var turn = TurnThatRead(("call-1", DocumentEnvelope(Scan, pages: 60)));
        turn.AddRange(TurnThatRead(("call-2", DocumentEnvelope(Lease, pages: 60))).Skip(1));

        var input = await SendAsync(turn, maxDocumentPages: 100);

        var outputs = Items(input).Where(i => Type(i) == "function_call_output").Select(o => o.ToJsonString()).ToList();
        outputs[0].ShouldContain("no longer in view");
        outputs[1].ShouldNotContain("no longer in view");
        Items(input).SelectMany(i => i["content"] is JsonArray parts ? parts.OfType<JsonObject>() : [])
            .Where(p => Type(p) == "input_file").ShouldHaveSingleItem()["filename"]!.GetValue<string>().ShouldBe("lease.pdf");
        _store.Deleted.ShouldBe(["call-1"]);
    }

    // Reads answered in one round are each their own call: judged together, two that fit only apart would
    // both leave view before the model saw either. The newest that fit are kept, as across rounds.
    [Fact]
    public async Task TwoPdfsReadInOneRound_PastThePageBudgetTogether_KeepTheNewer()
    {
        var input = await SendAsync(
            TurnThatRead(("call-1", DocumentEnvelope(Scan, pages: 60)), ("call-2", DocumentEnvelope(Lease, pages: 60))),
            maxDocumentPages: 100);

        var outputs = Items(input).Where(i => Type(i) == "function_call_output").Select(o => o.ToJsonString()).ToList();
        outputs[0].ShouldContain("no longer in view");
        outputs[1].ShouldNotContain("no longer in view");
        Items(input).SelectMany(i => i["content"] is JsonArray parts ? parts.OfType<JsonObject>() : [])
            .Where(p => Type(p) == "input_file").ShouldHaveSingleItem()["filename"]!.GetValue<string>().ShouldBe("lease.pdf");
        _store.Deleted.ShouldBe(["call-1"]);
    }

    // A model's window bounds the pages it is sent too: a hundred pages estimate past a 128k window's
    // share, and sent anyway the truncator would drop the round holding the read and the model would read
    // it again. Named as too long for this model instead, its round kept, and the bytes kept for a model
    // with room for them.
    [Fact]
    public async Task APdfTooLongForTheModelsWindow_IsNamedAsSo_AndItsRoundKept()
    {
        var input = await SendAsync(TurnThatRead(("call-2", DocumentEnvelope(Lease, pages: 100))), maxContextTokens: 128_000);

        var output = Items(input).Single(i => Type(i) == "function_call_output").ToJsonString();
        output.ShouldContain("too long");
        output.ShouldContain("sandbox");
        output.ShouldNotContain("Read it again");
        Items(input).ShouldContain(i => Type(i) == "function_call");
        Items(input).SelectMany(i => i["content"] is JsonArray parts ? parts.OfType<JsonObject>() : [])
            .ShouldNotContain(p => Type(p) == "input_file");
        _store.Deleted.ShouldBeEmpty();
    }

    // What is never sent weighs nothing: an older short read still goes beside it.
    [Fact]
    public async Task APdfTooLongForTheWindow_LeavesAnOlderShortReadInView()
    {
        var turn = TurnThatRead(("call-1", DocumentEnvelope(Scan, pages: 2)));
        turn.AddRange(TurnThatRead(("call-2", DocumentEnvelope(Lease, pages: 100))).Skip(1));

        var input = await SendAsync(turn, maxContextTokens: 128_000);

        Items(input).SelectMany(i => i["content"] is JsonArray parts ? parts.OfType<JsonObject>() : [])
            .Where(p => Type(p) == "input_file").ShouldHaveSingleItem()["filename"]!.GetValue<string>().ShouldBe("scan.pdf");
    }

    private static List<ChatMessage> TurnThatRead(params (string CallId, JsonNode Envelope)[] reads) =>
    [
        new(ChatRole.User, "what do these say?"),
        new(ChatRole.Assistant, reads.Select(r => (AIContent)new FunctionCallContent(
            r.CallId, "domain__filesystem__file_read", new Dictionary<string, object?> { ["filePath"] = "x" })).ToList()),
        new(ChatRole.Tool, reads.Select(r => (AIContent)new FunctionResultContent(r.CallId, r.Envelope)).ToList())
    ];

    private static JsonNode DocumentEnvelope(string path, int pages) => FsResultContract.ToNode(new FsDocumentReadResult
    {
        FilePath = path, MediaType = "application/pdf", SizeBytes = 6, Pages = pages, Shown = true
    });

    private static JsonNode AudioEnvelope(string path) => FsResultContract.ToNode(new FsAudioReadResult
    {
        FilePath = path, MediaType = "audio/mp4", SizeBytes = 900, DurationSeconds = 900,
        FromSeconds = 0, ToSeconds = 600, Shown = true, ClipBytes = 10
    });

    private async Task<JsonArray> SendAsync(
        List<ChatMessage> messages,
        bool acceptsDocuments = true,
        int? maxDocumentPages = null,
        int? maxContextTokens = null)
    {
        var recording = new RecordingResponsesHandler();
        var client = new OpenRouterChatClient(
            "http://localhost/api/v1", "test-key", "test-model",
            transportHandler: recording,
            readImageStore: _store,
            mediaLimits: new MediaLimits { ReadDocumentPages = maxDocumentPages ?? MediaLimits.Default.ReadDocumentPages },
            inputs: ModelThat.Takes(documents: acceptsDocuments),
            maxContextTokens: maxContextTokens);
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ConversationContextMeta.OptionsKey] = new ConversationContext(
                    "agent", Conversation, "alice", new ReplyTarget("signalr", "topic"))
            }
        };

        await foreach (var _ in client.GetStreamingResponseAsync(messages, options))
        {
        }

        return recording.Bodies[0]["input"]!.AsArray();
    }

    private static List<JsonObject> Items(JsonArray input) => input.OfType<JsonObject>().ToList();

    private static string? Type(JsonObject item) => item["type"]?.GetValue<string>();

    private static List<string> Texts(IEnumerable<JsonObject> parts) =>
        parts.Where(p => Type(p) == "input_text").Select(p => p["text"]!.GetValue<string>()).ToList();

    // Each entry's bytes are its own key, so a part on the wire says which it carries.
    private sealed class FakeStore : IReadImageStore
    {
        private readonly Dictionary<string, ReadImage> _entries = [];

        public List<string> Deleted { get; } = [];

        public void Put(string callId, string path, string mediaType) =>
            _entries[callId] = new ReadImage { VirtualPath = path, MediaType = mediaType, Bytes = Encoding.UTF8.GetBytes(callId) };

        public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct)
        {
            _entries[callId] = image;
            return Task.CompletedTask;
        }

        public Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
            Task.FromResult(conversationId == Conversation ? _entries.GetValueOrDefault(callId) : null);

        public Task DeleteAsync(string conversationId, string callId, CancellationToken ct)
        {
            Deleted.Add(callId);
            _entries.Remove(callId);
            return Task.CompletedTask;
        }
    }
}