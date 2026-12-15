using Domain.DTOs.WebChat;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.Services;

public sealed partial class StreamingServiceTests
{
    // Another person's message (or the sender's other device's) reaches this page only on the stream it reads.
    [Fact]
    public async Task SendMessageAsync_AMessageSomebodyElseSentOnTheStream_IsDrawnBeforeItsReply()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage
            {
                Content = "Yo pongo el vino.",
                UserMessage = new UserMessageInfo("carlos", DateTimeOffset.UtcNow, "Carlos", "their-send")
            },
            new ChatStreamMessage { Content = "Apuntado.", MessageId = "m1" });

        await SendAndDrainAsync(topic);

        var messages = MessagesFor(topic.TopicId);
        messages.Select(m => (m.Role, m.Content, m.SenderName)).ShouldBe(
            [("user", "Yo pongo el vino.", "Carlos"), ("assistant", "Apuntado.", null)]);
    }

    // Named, the bubbles can be rewritten or forked from without a reload.
    [Fact]
    public async Task SendMessageAsync_OnceTheReplyEnds_NamesItsBubblesFromTheHistory()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
            [new ChatMessageModel { Role = "user", Content = "test", CorrelationId = "mine" }]));
        _messagingService.EnqueueMessages(new ChatStreamMessage { Content = "Apuntado.", MessageId = "m1" });
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e1"),
            new ChatHistoryMessage("m1", "assistant", "Apuntado.", null, null, EntryId: "e2"));

        await SendAndDrainAsync(topic);

        await Eventually.Until(() => MessagesFor(topic.TopicId).All(m => m.EntryId is not null),
            "the page reads the history once the reply ends");
        MessagesFor(topic.TopicId).Select(m => m.EntryId).ShouldBe(["e1", "e2"]);
    }

    // Another person's turn begun and answered while this page's send held the topic reaches it on no wire:
    // the resume lost the topic to the send, whose stream opened after that turn ended.
    [Fact]
    public async Task SendMessageAsync_TheHistoryHoldsAnotherPersonsTurnThePageNeverDrew_ItIsDrawnInItsPlace()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
            [new ChatMessageModel { Role = "user", Content = "test", CorrelationId = "mine" }]));
        _messagingService.EnqueueMessages(new ChatStreamMessage { Content = "OK", MessageId = "m2" });
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "Ana's", "ana", null, EntryId: "e1"),
            new ChatHistoryMessage("m1", "assistant", "OK", null, null, EntryId: "e2"),
            new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e3"),
            new ChatHistoryMessage("m2", "assistant", "OK", null, null, EntryId: "e4"));

        await SendAndDrainAsync(topic);

        await Eventually.Until(() => MessagesFor(topic.TopicId).Any(m => m.Content == "Ana's"), "Ana's turn to be drawn");
        MessagesFor(topic.TopicId).Select(m => m.EntryId).ShouldBe(["e1", "e2", "e3", "e4"]);
    }

    // The agent keeps a stopped reply after the stop ends the stream, so the first read can come too early.
    [Fact]
    public async Task SendMessageAsync_AReplyKeptAfterItsStreamEnded_IsStillNamed()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
            [new ChatMessageModel { Role = "user", Content = "test", CorrelationId = "mine" }]));
        _messagingService.EnqueueMessages(new ChatStreamMessage { Content = "Once upon ", MessageId = "m1" });
        _topicService.HistoryAnswers.Enqueue([]);
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e1"),
            new ChatHistoryMessage("m1", "assistant", "Once upon ", null, null, EntryId: "e2", IsInterrupted: true));

        await SendAndDrainAsync(topic);

        await Eventually.Until(() => MessagesFor(topic.TopicId).All(m => m.EntryId is not null),
            "the page asks again once the agent has kept the reply");
        MessagesFor(topic.TopicId).Last().IsInterrupted.ShouldBeTrue();
    }

    // A page that took a reply up again as it ended holds the call it drew and nothing said: read before
    // the reply was kept, the conversation named everything the page had words for, and the page stopped
    // asking with the call unanswered for good. A call with nothing said under it is a reply not yet read.
    [Fact]
    public async Task CatchUpWithHistoryAsync_ACallDrawnWithNothingSaidUnderIt_IsAskedAboutUntilItsReplyIsKept()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
        [
            new ChatMessageModel { Role = "user", Content = "test", EntryId = "e1" },
            new ChatMessageModel { Role = "assistant", MessageId = "m1", Tools = [new ToolCallStep { CallId = "c1", Name = "glob" }] }
        ]));
        _topicService.HistoryAnswers.Enqueue([new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e1")]);
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e1"),
            new ChatHistoryMessage("m2", "assistant", "Done", null, null, EntryId: "e2",
                Steps: [new TurnStep(Tool: new ToolCallStep { CallId = "c1", Name = "glob", Result = "a.txt" })]));

        await _service.CatchUpWithHistoryAsync(topic);

        MessagesFor(topic.TopicId).Select(m => m.Content).ShouldBe(["test", "", "Done"]);
    }

    // The row's preview and badge come off the conversation's record, which the agent may write after the
    // stream's end.
    [Fact]
    public async Task SendMessageAsync_AReplyKeptAfterItsStreamEnded_ItsRowAndReadMarkAreReadOnceItIsKept()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
            [new ChatMessageModel { Role = "user", Content = "test", CorrelationId = "mine" }]));
        _dispatcher.Dispatch(new SelectTopic(topic.TopicId));
        var rowReads = new List<bool>();
        using var counting = _dispatcher.RegisterHandler<RefreshTopicList>(_ =>
        {
            lock (rowReads)
            {
                rowReads.Add(MessagesFor(topic.TopicId).All(m => m.EntryId is not null));
            }
        });
        _messagingService.EnqueueMessages(new ChatStreamMessage { Content = "Done", MessageId = "m1" });
        _topicService.HistoryAnswers.Enqueue([]);
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e1"),
            new ChatHistoryMessage("m1", "assistant", "Done", null, null, EntryId: "e2"));

        await SendAndDrainAsync(topic);

        await Eventually.Until(() => { lock (rowReads) { return rowReads.Count > 0; } }, "the row to be read");
        lock (rowReads)
        {
            rowReads.ShouldBe([true], "read once, with the turn kept");
        }

        _topicService.MarkedReadTopicIds.ShouldBe([topic.TopicId]);
    }

    [Fact]
    public async Task SendMessageAsync_AnotherPersonRepeatingTheSameWords_IsDrawnAgain()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
        [
            new ChatMessageModel { Role = "user", Content = "ok", SenderId = "carlos", CorrelationId = "first" },
            new ChatMessageModel { Role = "assistant", Content = "Vale.", MessageId = "m0" }
        ]));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "ok", UserMessage = new UserMessageInfo("carlos", DateTimeOffset.UtcNow, "Carlos", "second") },
            new ChatStreamMessage { Content = "Vale otra vez.", MessageId = "m1" });

        await SendAndDrainAsync(topic);

        MessagesFor(topic.TopicId).Count(m => m is { Role: "user", Content: "ok" }).ShouldBe(2);
    }

    [Fact]
    public async Task SendMessageAsync_ThisPagesOwnMessageOnTheStream_IsNotDrawnTwice()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var pipeline = new MessagePipeline(_dispatcher, _messagesStore, _topicStreams, NullLogger<MessagePipeline>.Instance);
        var service = new StreamingService(_messagingService, _dispatcher, _topicService, _topicsStore, _messagesStore,
            _agentSettingsStore, new ComposerStore(_dispatcher), _topicStreams, pipeline, new PageVisibility(_dispatcher));
        var mine = pipeline.SubmitUserMessage(topic.TopicId, "hola", "ana");
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "hola", UserMessage = new UserMessageInfo("ana", DateTimeOffset.UtcNow, "Ana", mine) },
            new ChatStreamMessage { Content = "Hola.", MessageId = "m1" });

        await service.SendMessageAsync(topic, "hola", mine);
        await DrainAsync(topic);

        MessagesFor(topic.TopicId).Select(m => m.Role).ShouldBe(["user", "assistant"]);
    }
}