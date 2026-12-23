using System.Text;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Extensions;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// A recording the model read goes where a read video's clip goes, for the same reason: OpenRouter
// refuses `input_audio` inside a tool result (400, probed 2026-12-05) and the model hears it in a
// user-role message straight after the round's results. Unlike a video there is nothing to show a model
// that does not hear instead, so it is told the recording was not played.
public class OpenRouterChatClientReadAudioTests
{
    private const string Conversation = "conv-1";
    private const string Note = "/sandbox/uploads/note.m4a";
    private const string Holiday = "/sandbox/uploads/holiday.mp4";

    private readonly FakeStore _store = new();

    public OpenRouterChatClientReadAudioTests()
    {
        _store.PutAudio("call-1", Note);
        _store.PutVideo("call-2", Holiday, stills: 1);
    }

    [Fact]
    public async Task AModelThatHears_IsPlayedTheRecording_InAMessageAfterTheToolResults()
    {
        var input = await SendAsync(TurnThatRead(("call-1", AudioEnvelope(Note))));

        var output = Items(input).Single(i => Type(i) == "function_call_output");
        output.ToJsonString().ShouldNotContain("input_audio");
        output.ToJsonString().ShouldContain(Note);

        var after = input[input.IndexOf(output) + 1]!.AsObject();
        after["role"]!.GetValue<string>().ShouldBe("user");
        var parts = after["content"]!.AsArray().OfType<JsonObject>().ToList();
        // Exactly the shape the probe was heard in, and nothing beside it: a client library that knows the part
        // by other fields writes those as null, and OpenRouter refuses the whole request for them (2026-12-23).
        var part = parts.Single(p => Type(p) == "input_audio");
        part.Select(p => p.Key).ShouldBe(["type", "input_audio"]);
        var audio = part["input_audio"]!.AsObject();
        audio["format"]!.GetValue<string>().ShouldBe("mp3");
        audio["data"]!.GetValue<string>().ShouldBe(Convert.ToBase64String(Encoding.UTF8.GetBytes("call-1")));
        Texts(parts).ShouldContain(t => t.Contains("recording") && t.Contains(Note) && t.Contains("600"));
    }

    [Fact]
    public async Task ARecordingAndAVideoReadInOneRound_FollowBothOutputs_InOneMessage_InOrder()
    {
        var input = await SendAsync(TurnThatRead(("call-1", AudioEnvelope(Note)), ("call-2", VideoEnvelope(Holiday))));

        input.Count.ShouldBe(6);
        var parts = input[^1]!["content"]!.AsArray().OfType<JsonObject>().ToList();
        parts.Select(Type).ShouldBe(["input_text", "input_audio", "input_text", "input_video"]);
        parts[^1].Select(p => p.Key).ShouldBe(["type", "video_url"]);
    }

    [Fact]
    public async Task AModelThatDoesNotHear_IsToldTheRecordingWasNotPlayed()
    {
        var input = await SendAsync(TurnThatRead(("call-1", AudioEnvelope(Note))), acceptsAudio: false);

        input.Count.ShouldBe(3);
        var output = Items(input).Single(i => Type(i) == "function_call_output").ToJsonString();
        output.ShouldContain("does not accept audio");
        output.ShouldNotContain("written down");
        input.ToJsonString().ShouldNotContain("input_audio");
    }

    // Played to one model, and the conversation then moved to one that is not: what it can have instead is
    // asked for by reading the stretch again, never made as the request is sent.
    [Fact]
    public async Task ARecordingNoLongerPlayed_SaysHowToHaveItWrittenDown()
    {
        var input = await SendAsync(TurnThatRead(("call-1", AudioEnvelope(Note))), acceptsAudio: false, soundWrittenDown: true);

        Items(input).Single(i => Type(i) == "function_call_output").ToJsonString()
            .ShouldContain("Read that stretch again to have what is heard in it written down");
    }

    [Fact]
    public async Task ARecordingPastTheClipBudget_IsNamedNotPlayed_AndForgotten()
    {
        var turn = TurnThatRead(("call-1", AudioEnvelope(Note)));
        turn.AddRange(TurnThatRead(("call-2", VideoEnvelope(Holiday))).Skip(1));

        var input = await SendAsync(turn, maxClipBytes: 15);

        input.ToJsonString().ShouldNotContain("input_audio");
        Items(input).First(i => Type(i) == "function_call_output").ToJsonString().ShouldContain("no longer in view");
        _store.Deleted.ShouldBe(["call-1"]);
    }

    private static List<ChatMessage> TurnThatRead(params (string CallId, JsonNode Envelope)[] reads) =>
    [
        new(ChatRole.User, "what is said in these?"),
        new(ChatRole.Assistant, reads.Select(r => (AIContent)new FunctionCallContent(
            r.CallId, "domain__filesystem__file_read", new Dictionary<string, object?> { ["filePath"] = "x" })).ToList()),
        new(ChatRole.Tool, reads.Select(r => (AIContent)new FunctionResultContent(r.CallId, r.Envelope)).ToList())
    ];

    private static JsonNode AudioEnvelope(string path) => FsResultContract.ToNode(new FsAudioReadResult
    {
        FilePath = path, MediaType = "audio/mp4", SizeBytes = 900, DurationSeconds = 900,
        FromSeconds = 0, ToSeconds = 600, Shown = true, ClipBytes = 10
    });

    private static JsonNode VideoEnvelope(string path) => FsResultContract.ToNode(new FsVideoReadResult
    {
        FilePath = path, MediaType = "video/mp4", SizeBytes = 900, DurationSeconds = 42,
        FromSeconds = 0, ToSeconds = 42, Shown = true, ClipBytes = 10, Stills = 1, StillBytes = 2
    });

    private async Task<JsonArray> SendAsync(
        List<ChatMessage> messages,
        bool acceptsVideo = true,
        bool acceptsImages = true,
        bool acceptsAudio = true,
        bool soundWrittenDown = false,
        long? maxPictureBytes = null,
        long? maxClipBytes = null)
    {
        var recording = new RecordingResponsesHandler();
        var client = new OpenRouterChatClient(
            "http://localhost/api/v1", "test-key", "test-model",
            transportHandler: recording,
            readImageStore: _store,
            mediaLimits: new MediaLimits
            {
                PictureBytes = maxPictureBytes ?? MediaLimits.Default.PictureBytes,
                ReadClipBytes = maxClipBytes ?? MediaLimits.Default.ReadClipBytes
            },
            modelAcceptsImages: _ => acceptsImages,
            modelAcceptsVideo: _ => acceptsVideo,
            modelAcceptsAudio: _ => acceptsAudio,
            soundWrittenDown: soundWrittenDown);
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

        public void PutAudio(string callId, string path) => _entries[callId] = Entry(path, "audio/mpeg", callId);

        public void PutVideo(string callId, string path, int stills)
        {
            _entries[callId] = Entry(path, "video/mp4", callId);
            for (var i = 0; i < stills; i++)
            {
                _entries[$"{callId}#{i}"] = Entry(path, "image/jpeg", $"{callId}#{i}");
            }
        }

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

        private static ReadImage Entry(string path, string mediaType, string key) =>
            new() { VirtualPath = path, MediaType = mediaType, Bytes = Encoding.UTF8.GetBytes(key) };
    }
}