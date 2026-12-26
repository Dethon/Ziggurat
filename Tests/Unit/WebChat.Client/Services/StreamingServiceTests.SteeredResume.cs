using Domain.Conversations;
using Domain.DTOs.WebChat;
using Infrastructure.StateManagers;
using McpChannelSignalR.Internal;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Components.Chat;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;

namespace Tests.Unit.WebChat.Client.Services;

public sealed partial class StreamingServiceTests
{
    // One chunk of a stream, the stored message it completes, and whether it ends a turn (which is when the
    // history keeps that turn).
    public sealed record Wrote(ChatStreamMessage Chunk, ChatMessage? Kept = null, bool EndsTurn = false);

    private static Wrote Person(string words) => new(
        new ChatStreamMessage { Content = words, UserMessage = new UserMessageInfo("ana", null, "Ana") },
        new ChatMessage(ChatRole.User, words));

    private static IEnumerable<Wrote> Model(string id, string? reasoning = null, string? words = null, string? call = null)
    {
        List<AIContent> contents =
        [
            .. reasoning is null ? [] : new AIContent[] { new TextReasoningContent(reasoning) },
            .. words is null ? [] : new AIContent[] { new TextContent(words) },
            .. call is null ? [] : new AIContent[] { new FunctionCallContent(call, "mcp__x__search", new Dictionary<string, object?> { ["q"] = "query" }) }
        ];
        var chunks = new List<ChatStreamMessage>
        {
            reasoning is null ? null! : new ChatStreamMessage { Reasoning = reasoning, MessageId = id },
            words is null ? null! : new ChatStreamMessage { Content = words, MessageId = id },
            call is null ? null! : new ChatStreamMessage { Tools = [TestTools.Call(call)], MessageId = id }
        }.Where(c => c is not null).ToList();
        return chunks.Select((chunk, index) =>
            new Wrote(chunk, index == chunks.Count - 1 ? new ChatMessage(ChatRole.Assistant, contents) { MessageId = id } : null));
    }

    private static Wrote Answer(string id, string call) => new(
        new ChatStreamMessage { Tools = [TestTools.Answer(call)], MessageId = id },
        new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call, "found")]) { MessageId = id });

    private static Wrote TurnEnd(string id) => new(new ChatStreamMessage { IsComplete = true, MessageId = id }, EndsTurn: true);

    // As a model that talks while it works writes it: reasoning under one id and words with a call under the
    // next, blank lines for words before some calls, a thought far longer than the history keeps of one,
    // and every round's answers under the turn's one answers id.
    private static readonly IReadOnlyList<Wrote> _steered =
    [
        Person("go"),
        .. Model("gen-1", reasoning: "plan"),
        .. Model("gen-2", words: "Portrait works.", call: "c1"),
        Answer("tools-1", "c1"),
        .. Model("gen-2a", reasoning: new string('p', ToolSteps.MaxReasoningLength + 500)),
        .. Model("gen-2b", words: "\n\n", call: "c1b"),
        Answer("tools-1", "c1b"),
        .. Model("gen-2c", words: "Landscape too.", call: "c1c"),
        Answer("tools-1", "c1c"),
        .. Model("gen-2d", words: "\n\n", call: "c1d"),
        Answer("tools-1", "c1d"),
        .. Model("gen-3", reasoning: "check", call: "c2"),
        Answer("tools-1", "c2"),
        TurnEnd("gen-3"),
        Person("Before you continue"),
        .. Model("gen-4", reasoning: "rethink", call: "c3"),
        Answer("tools-2", "c3"),
        .. Model("gen-5", reasoning: "rebuild"),
        .. Model("gen-6", words: "A bigger change.", call: "c4"),
        Answer("tools-2", "c4"),
        .. Model("gen-7", words: "More of it.", call: "c5"),
        Answer("tools-2", "c5"),
        TurnEnd("gen-7"),
        Person("And smaller"),
        .. Model("gen-8", reasoning: "shrink", call: "c6"),
        Answer("tools-3", "c6"),
        .. Model("gen-9", words: "Done."),
        TurnEnd("gen-9")
    ];

    // A reply of hundreds of messages after a steer, as an agent that builds something for half an hour writes.
    private static readonly IReadOnlyList<Wrote> _long =
    [
        Person("go"),
        .. Model("gen-0", words: "Starting.", call: "c0"),
        Answer("tools-1", "c0"),
        TurnEnd("gen-0"),
        Person("Before you continue"),
        .. Enumerable.Range(1, 80).SelectMany(i => (IEnumerable<Wrote>)
        [
            .. Model($"think-{i}", reasoning: $"thought {i}"),
            .. Model($"say-{i}", words: i % 5 == 0 ? $"Step {i}." : null, call: $"k{i}"),
            Answer("tools-2", $"k{i}")
        ]),
        .. Model("gen-last", words: "Done."),
        TurnEnd("gen-last")
    ];

    private static string Drawn(IReadOnlyList<ChatMessageModel> messages) => string.Join("\n", TurnLayout.Rows(messages)
        .Select(r => $"{r.Role}: {r.Content} [{string.Join(' ', (r.Activity ?? []).Select(s =>
            s.Tool is { } tool ? $"{tool.CallId}:{(tool.Name is not null && tool.HasAnswered ? "answered" : "open")}" : s.Text![..Math.Min(20, s.Text!.Length)]))}]"));

    // The hub's state of a stream that wrote this much.
    private static ReplyResumed Back(StoredTopic topic, StreamBuffer buffer, IReadOnlyList<Wrote> written) => new(
        topic.TopicId,
        new StreamState(
            true, buffer.GetAll(), buffer.GetAll()[^1].MessageId ?? "",
            written.Last(w => w.Chunk.UserMessage is not null).Chunk.Content, "ana"));

    // What a page coming back draws is what a page that never left drew, wherever in the reply it comes
    // back: the history as it stood then (every turn that had ended) and the hub's buffer of the stream,
    // rebuilt, against the same stream read live to that point.
    [Theory]
    [MemberData(nameof(Replies))]
    public async Task APageComingBackMidReply_DrawsWhatAPageThatStayedDrew(string _, IReadOnlyList<Wrote> reply, int step)
    {
        var differences = new List<string>();
        foreach (var k in Enumerable.Range(1, reply.Count).Where(k => k % step == 0 || k == reply.Count))
        {
            var written = reply.Take(k).ToList();

            using var stayed = new StreamingServiceTests();
            var topic = stayed.CreateTopic();
            stayed._dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
            stayed._messagingService.EnqueueMessages([.. written.Select(w => w.Chunk)]);
            await stayed.SendAndDrainAsync(topic);
            var expected = Drawn(stayed.MessagesFor(topic.TopicId));

            var kept = written.Take(written.FindLastIndex(w => w.EndsTurn) + 1).Select(w => w.Kept).OfType<ChatMessage>().ToList();
            var history = ChatHistoryProjection
                .Project(new ConversationHistory(kept, new Dictionary<string, SlotVersions>()), 1, 1)
                .Select(h => h.ToChatMessageModel())
                .ToList();
            var buffer = new StreamBuffer();
            written.Select((w, i) => w.Chunk with { SequenceNumber = i + 1 }).ToList().ForEach(buffer.Add);

            var shown = PageConversation.Nothing.Take(new MessagesLoaded(topic.TopicId, history));
            var resumed = Back(topic, buffer, written);
            var streaming = shown.LeftToTheLiveBuffer(resumed);
            var merged = shown.Take(resumed).Messages;
            IReadOnlyList<ChatMessageModel> page = streaming.HasContent
                && (streaming.MessageId is null || merged.All(m => m.MessageId != streaming.MessageId))
                ? [.. merged, streaming]
                : merged;
            if (Drawn(page) != expected)
            {
                differences.Add($"--- after chunk {k} ---\nstayed:\n{expected}\ncame back:\n{Drawn(page)}");
            }
        }

        differences.ShouldBeEmpty(string.Join("\n\n", differences));
    }

    // And having come back, it reads the rest of the reply to the same end.
    [Theory]
    [MemberData(nameof(Replies))]
    public async Task APageComingBackMidReply_ReadsTheRestToWhatAPageThatStayedDrew(string _, IReadOnlyList<Wrote> reply, int step)
    {
        using var stayed = new StreamingServiceTests();
        var whole = stayed.CreateTopic();
        stayed._dispatcher.Dispatch(new MessagesLoaded(whole.TopicId, []));
        stayed._messagingService.EnqueueMessages([.. reply.Select(w => w.Chunk)]);
        await stayed.SendAndDrainAsync(whole);
        var expected = Drawn(stayed.MessagesFor(whole.TopicId));

        var differences = new List<string>();
        foreach (var k in Enumerable.Range(1, reply.Count - 1).Where(k => k % step == 0))
        {
            var written = reply.Take(k).ToList();
            var kept = written.Take(written.FindLastIndex(w => w.EndsTurn) + 1).Select(w => w.Kept).OfType<ChatMessage>().ToList();
            var history = ChatHistoryProjection
                .Project(new ConversationHistory(kept, new Dictionary<string, SlotVersions>()), 1, 1)
                .Select(h => h.ToChatMessageModel())
                .ToList();
            var buffer = new StreamBuffer();
            written.Select((w, i) => w.Chunk with { SequenceNumber = i + 1 }).ToList().ForEach(buffer.Add);

            using var returned = new StreamingServiceTests();
            var topic = returned.CreateTopic();
            returned._dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, history));
            returned._messagingService.EnqueueMessages([.. reply.Skip(k).Select(w => w.Chunk)]);
            await returned.ResumeAndDrainAsync(topic, Back(topic, buffer, written));
            var drawn = Drawn(returned.MessagesFor(topic.TopicId));
            if (drawn != expected)
            {
                differences.Add($"--- back after chunk {k} ---\nstayed:\n{expected}\ncame back:\n{drawn}");
            }
        }

        differences.ShouldBeEmpty(string.Join("\n\n", differences));
    }

    public static TheoryData<string, IReadOnlyList<Wrote>, int> Replies => new()
    {
        { "steered twice", _steered, 1 },
        { "steered, then hundreds of messages", _long, 7 }
    };
}