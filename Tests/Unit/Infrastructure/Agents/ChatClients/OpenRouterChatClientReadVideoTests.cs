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

// A video the model read is shown the way the provider lets a video be shown: never inside the tool
// result (OpenRouter refuses `input_video` there and drops a video `input_file` without a word, probed
// 2026-12-05), but as one user-role message straight after the round's tool results, a labelled
// `input_video` part per clip. A model that only sees pictures gets the stills inside the result, the
// way a read image goes; one that sees neither is told so.
public class OpenRouterChatClientReadVideoTests
{
    private const string Conversation = "conv-1";
    private const string Holiday = "/sandbox/uploads/holiday.mp4";
    private const string Party = "/sandbox/uploads/party.mov";

    private readonly FakeStore _store = new();

    public OpenRouterChatClientReadVideoTests()
    {
        _store.PutVideo("call-1", Holiday, stills: 2);
        _store.PutVideo("call-2", Party, stills: 2);
    }

    [Fact]
    public async Task AVideoModel_IsShownTheClip_InAMessageAfterTheToolResults_NeverInsideOne()
    {
        var input = await SendAsync(TurnThatRead(("call-1", Holiday)));

        var output = Items(input).Single(i => Type(i) == "function_call_output");
        output.ToJsonString().ShouldNotContain("input_video");
        output.ToJsonString().ShouldNotContain("input_file");
        output.ToJsonString().ShouldContain(Holiday);

        var after = input[input.IndexOf(output) + 1]!.AsObject();
        after["role"]!.GetValue<string>().ShouldBe("user");
        var parts = after["content"]!.AsArray().OfType<JsonObject>().ToList();
        Videos(parts).ShouldBe([VideoUrl("call-1")]);
        Texts(parts).ShouldContain(t => t.Contains(Holiday) && t.Contains("0") && t.Contains("42"));
    }

    // Gemini answers a round's calls together, so its outputs stay together and the clips follow them.
    [Fact]
    public async Task TwoVideosReadInOneRound_FollowBothOutputs_InOneMessage_InOrder()
    {
        var input = await SendAsync(TurnThatRead(("call-1", Holiday), ("call-2", Party)));

        var types = input.Select(i => i!["role"]?.GetValue<string>() ?? Type(i.AsObject())).ToList();
        types.ShouldBe(["user", "function_call", "function_call", "function_call_output", "function_call_output", "user"]);
        var parts = input[^1]!["content"]!.AsArray().OfType<JsonObject>().ToList();
        Videos(parts).ShouldBe([VideoUrl("call-1"), VideoUrl("call-2")]);
    }

    [Fact]
    public async Task AModelThatOnlySeesPictures_IsShownTheStills_InsideTheResult()
    {
        var input = await SendAsync(TurnThatRead(("call-1", Holiday)), acceptsVideo: false);

        input.Count.ShouldBe(3);
        var output = Items(input).Single(i => Type(i) == "function_call_output");
        var images = output["output"]!.AsArray().OfType<JsonObject>()
            .Where(p => Type(p) == "input_image").Select(p => p["image_url"]!.GetValue<string>()).ToList();
        images.ShouldBe([StillUrl("call-1", 0), StillUrl("call-1", 1)]);
        output.ToJsonString().ShouldNotContain("input_video");
    }

    // Each frame follows the moment it shows, so what is seen can be said to the second.
    [Fact]
    public async Task EachStill_IsShownAfterItsMoment()
    {
        var turn = TurnThatRead(("call-1", Holiday));
        turn[^1] = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("call-1", Envelope(Holiday, withClip: false, at: [12, 12.5]))]);

        var input = await SendAsync(turn, acceptsVideo: false);

        var parts = Items(input).Single(i => Type(i) == "function_call_output")["output"]!.AsArray().OfType<JsonObject>().ToList();
        parts.Skip(parts.Count - 4).Select(p => p["text"]?.GetValue<string>() ?? p["image_url"]!.GetValue<string>())
            .ShouldBe(["[12 s]", StillUrl("call-1", 0), "[12.5 s]", StillUrl("call-1", 1)]);
    }

    // Sound read with the frames goes where a recording does, after the results, and the frames stay inside.
    [Fact]
    public async Task ItsSound_IsPlayedAfterTheResults_ToAModelThatHears()
    {
        _store.PutSound("call-1", Holiday);

        var input = await SendAsync(TurnWithSound(), acceptsVideo: false);

        var output = Items(input).Single(i => Type(i) == "function_call_output");
        output.ToJsonString().ShouldContain("input_image");
        output.ToJsonString().ShouldNotContain("input_audio");
        var after = input[input.IndexOf(output) + 1]!["content"]!.AsArray().OfType<JsonObject>().ToList();
        after.Single(p => Type(p) == "input_audio")["input_audio"]!["data"]!.GetValue<string>()
            .ShouldBe(Convert.ToBase64String(Encoding.UTF8.GetBytes("call-1#sound")));
    }

    [Fact]
    public async Task ItsSound_ToAModelNotPlayedIt_IsSaidNotToBe_BesideTheFrames()
    {
        _store.PutSound("call-1", Holiday);

        var input = await SendAsync(TurnWithSound(), acceptsVideo: false, acceptsAudio: false);

        input.Count.ShouldBe(3);
        var output = Items(input).Single(i => Type(i) == "function_call_output").ToJsonString();
        output.ShouldContain("input_image");
        output.ShouldContain("sound of that stretch was not played");
        output.ShouldNotContain("input_audio");
    }

    // The sound weighs with the clips, and goes with its frames when they do.
    [Fact]
    public async Task ItsSoundPastTheClipsBudget_GoesWithItsFrames()
    {
        _store.PutSound("call-1", Holiday);

        var input = await SendAsync(TurnWithSound(), acceptsVideo: false, maxClipBytes: 15);

        Items(input).Single(i => Type(i) == "function_call_output").ToJsonString().ShouldContain("no longer in view");
        _store.Deleted.ShouldContain("call-1#sound");
    }

    private static List<ChatMessage> TurnWithSound()
    {
        var turn = TurnThatRead(("call-1", Holiday));
        turn[^1] = new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("call-1", Envelope(Holiday, withClip: false, soundBytes: 20))]);
        return turn;
    }

    // What the tool writes for a picture model: no clip named, and the stills shown.
    [Fact]
    public async Task AReadMadeForStillsAlone_IsShownItsStills()
    {
        await _store.DeleteAsync(Conversation, "call-1", default);

        var input = await SendAsync(TurnThatRead(false, ("call-1", Holiday)), acceptsVideo: false);

        var output = Items(input).Single(i => Type(i) == "function_call_output");
        output["output"]!.AsArray().OfType<JsonObject>().Where(p => Type(p) == "input_image")
            .Select(p => p["image_url"]!.GetValue<string>()).ShouldBe([StillUrl("call-1", 0), StillUrl("call-1", 1)]);
    }

    // A read made for a picture model kept its stills alone; switched to a model that watches video, the
    // stretch is named as out of view, to be read again, rather than sent as stills it was not asked for.
    [Fact]
    public async Task AReadMadeForStillsAlone_ToAVideoModelLater_IsNamedAsOutOfView()
    {
        await _store.DeleteAsync(Conversation, "call-1", default);

        var input = await SendAsync(TurnThatRead(("call-1", Holiday)));

        input.Count.ShouldBe(3);
        var output = Items(input).Single(i => Type(i) == "function_call_output").ToJsonString();
        output.ShouldContain("no longer in view");
        output.ShouldNotContain("input_image");
    }

    [Fact]
    public async Task AModelThatSeesNeither_IsToldTheVideoWasNotShown()
    {
        var input = await SendAsync(TurnThatRead(("call-1", Holiday)), acceptsVideo: false, acceptsImages: false, acceptsAudio: false);

        input.Count.ShouldBe(3);
        var output = Items(input).Single(i => Type(i) == "function_call_output").ToJsonString();
        output.ShouldContain("does not accept video");
        output.ShouldNotContain("input_image");
        output.ShouldNotContain("with sound");
    }

    // Read by a model that saw it, and the conversation moved to one that sees nothing: its sound can still be
    // had, unless the read already has it in words.
    [Fact]
    public async Task AModelThatSeesNeither_IsToldItMayReadItAgainForTheSound()
    {
        (await outputAsync(heard: null)).ShouldContain("Read that stretch again with sound");
        (await outputAsync(heard: "[2] a bell")).ShouldNotContain("Read that stretch again");

        async Task<string> outputAsync(string? heard)
        {
            var turn = TurnThatRead(("call-1", Holiday));
            turn[^1] = new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent("call-1", Envelope(Holiday, withClip: false, heard: heard))]);
            var input = await SendAsync(
                turn, acceptsVideo: false, acceptsImages: false, acceptsAudio: false, soundWrittenDown: true);
            return Items(input).Single(i => Type(i) == "function_call_output").ToJsonString();
        }
    }

    // A clip weighs what it was made to, and counts toward the request's bytes like a picture does: an
    // older clip past the cap is named, not sent, and its bytes forgotten.
    [Fact]
    public async Task AClipPastTheBytesCap_IsNamedNotShown_AndForgotten()
    {
        var turn = TurnThatRead(("call-1", Holiday));
        turn.AddRange(TurnThatRead(("call-2", Party)).Skip(1));

        var input = await SendAsync(turn, maxPictureBytes: 15);

        var parts = input.OfType<JsonObject>().Where(i => i["role"]?.GetValue<string>() == "user")
            .SelectMany(i => i["content"]!.AsArray().OfType<JsonObject>()).ToList();
        Videos(parts).ShouldBe([VideoUrl("call-2")]);
        Items(input).First(i => Type(i) == "function_call_output").ToJsonString().ShouldContain("no longer in view");
        _store.Deleted.ShouldBe(["call-1", "call-1#0", "call-1#1"], ignoreOrder: true);
    }

    // Clips have a budget of their own, under the pictures': a long video read a stretch at a time puts
    // a clip in every round, and only the newest that fit the budget are sent.
    [Fact]
    public async Task ReadClipsPastTheirOwnBudget_AreNamedNotShown_NewestKept()
    {
        var turn = TurnThatRead(("call-1", Holiday));
        turn.AddRange(TurnThatRead(("call-2", Party)).Skip(1));

        var input = await SendAsync(turn, maxClipBytes: 15);

        var parts = input.OfType<JsonObject>().Where(i => i["role"]?.GetValue<string>() == "user")
            .SelectMany(i => i["content"]!.AsArray().OfType<JsonObject>()).ToList();
        Videos(parts).ShouldBe([VideoUrl("call-2")]);
        Items(input).First(i => Type(i) == "function_call_output").ToJsonString().ShouldContain("no longer in view");
    }

    // The empty-reply retry asks after a tool result; a clip message after the results is not the person.
    [Fact]
    public async Task AnEmptyReplyAfterAVideoRead_IsStillAskedForAgain()
    {
        var wire = new EmptyThenTextHandler();

        await SendAsync(TurnThatRead(("call-1", Holiday)), wire: wire);

        wire.Requests.ShouldBe(2);
    }

    private static List<ChatMessage> TurnThatRead(params (string CallId, string Path)[] reads) => TurnThatRead(true, reads);

    private static List<ChatMessage> TurnThatRead(bool withClip, params (string CallId, string Path)[] reads) =>
    [
        new(ChatRole.User, "what happens in these?"),
        new(ChatRole.Assistant, reads.Select(r => (AIContent)new FunctionCallContent(
            r.CallId, "domain__filesystem__file_read", new Dictionary<string, object?> { ["filePath"] = r.Path })).ToList()),
        new(ChatRole.Tool, reads.Select(r => (AIContent)new FunctionResultContent(r.CallId, Envelope(r.Path, withClip))).ToList())
    ];

    private static JsonNode Envelope(string path, bool withClip = true, double[]? at = null, long? soundBytes = null, string? heard = null) => FsResultContract.ToNode(new FsVideoReadResult
    {
        FilePath = path,
        MediaType = "video/mp4",
        SizeBytes = 900,
        DurationSeconds = 42,
        FromSeconds = 0,
        ToSeconds = 42,
        Shown = true,
        ClipBytes = withClip ? 10 : null,
        Stills = 2,
        StillBytes = 4,
        StillSeconds = at,
        SoundBytes = soundBytes,
        Heard = heard
    });

    private async Task<JsonArray> SendAsync(
        List<ChatMessage> messages,
        bool acceptsVideo = true,
        bool acceptsImages = true,
        bool acceptsAudio = true,
        bool soundWrittenDown = false,
        long? maxPictureBytes = null,
        HttpMessageHandler? wire = null,
        long? maxClipBytes = null)
    {
        var recording = new RecordingResponsesHandler();
        var client = new OpenRouterChatClient(
            "http://localhost/api/v1", "test-key", "test-model",
            transportHandler: wire ?? recording,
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

        return wire is null ? recording.Bodies[0]["input"]!.AsArray() : [];
    }

    private static List<JsonObject> Items(JsonArray input) => input.OfType<JsonObject>().ToList();

    private static string? Type(JsonObject item) => item["type"]?.GetValue<string>();

    private static List<string> Videos(IEnumerable<JsonObject> parts) =>
        parts.Where(p => Type(p) == "input_video").Select(p => p["video_url"]!.GetValue<string>()).ToList();

    private static List<string> Texts(IEnumerable<JsonObject> parts) =>
        parts.Where(p => Type(p) == "input_text").Select(p => p["text"]!.GetValue<string>()).ToList();

    private static string VideoUrl(string callId) =>
        $"data:video/mp4;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(callId))}";

    private static string StillUrl(string callId, int index) =>
        $"data:image/jpeg;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes($"{callId}#{index}"))}";

    // An empty reply, then a word: the retry after a tool result is what is counted.
    private sealed class EmptyThenTextHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var text = Requests == 1 ? "" : "seen";
            var sse = $$$"""
                event: response.created
                data: {"type":"response.created","response":{"id":"resp_{{{Requests}}}","object":"response","status":"in_progress","store":false}}

                event: response.output_text.delta
                data: {"type":"response.output_text.delta","item_id":"msg_{{{Requests}}}","output_index":0,"content_index":0,"delta":"{{{text}}}"}

                event: response.completed
                data: {"type":"response.completed","response":{"id":"resp_{{{Requests}}}","object":"response","status":"completed","store":false,"output":[]}}


                """;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            });
        }
    }

    // Each entry's bytes are its own key, so a part on the wire says which it carries.
    private sealed class FakeStore : IReadImageStore
    {
        private readonly Dictionary<string, ReadImage> _entries = [];

        public List<string> Deleted { get; } = [];

        public void PutVideo(string callId, string path, int stills)
        {
            _entries[callId] = Entry(path, "video/mp4", callId);
            for (var i = 0; i < stills; i++)
            {
                _entries[$"{callId}#{i}"] = Entry(path, "image/jpeg", $"{callId}#{i}");
            }
        }

        public void PutSound(string callId, string path) =>
            _entries[$"{callId}#sound"] = Entry(path, "audio/mpeg", $"{callId}#sound");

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