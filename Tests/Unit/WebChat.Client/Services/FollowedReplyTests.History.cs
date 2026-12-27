using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.Services;

public sealed partial class FollowedReplyTests
{
    // Another person's message (or the sender's other device's) reaches this page only on the stream it reads.
    [Fact]
    public async Task AReply_AMessageSomebodyElseSentOnTheStream_IsDrawnBeforeItsReply()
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

        await FollowAndDrainAsync(topic);

        var messages = MessagesFor(topic.TopicId);
        messages.Select(m => (m.Role, m.Content, m.SenderName)).ShouldBe(
            [("user", "Yo pongo el vino.", "Carlos"), ("assistant", "Apuntado.", null)]);
    }

    // Named, the bubbles can be rewritten or forked from without a reload.
    [Fact]
    public async Task AReply_OnceTheReplyEnds_NamesItsBubblesFromTheHistory()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
            [new ChatMessageModel { Role = "user", Content = "test", CorrelationId = "mine" }]));
        _messagingService.EnqueueMessages(new ChatStreamMessage { Content = "Apuntado.", MessageId = "m1" });
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e1", SentAs: "mine"),
            new ChatHistoryMessage("m1", "assistant", "Apuntado.", null, null, EntryId: "e2"));

        await FollowAndDrainAsync(topic);

        await Eventually.Until(() => MessagesFor(topic.TopicId).All(m => m.EntryId is not null),
            "the page reads the history once the reply ends");
        MessagesFor(topic.TopicId).Select(m => m.EntryId).ShouldBe(["e1", "e2"]);
    }

    // Another person's turn begun and answered while this page's send held the topic reaches it on no wire:
    // the resume lost the topic to the send, whose stream opened after that turn ended.
    [Fact]
    public async Task AReply_TheHistoryHoldsAnotherPersonsTurnThePageNeverDrew_ItIsDrawnInItsPlace()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
            [new ChatMessageModel { Role = "user", Content = "test", CorrelationId = "mine" }]));
        _messagingService.EnqueueMessages(new ChatStreamMessage { Content = "OK", MessageId = "m2" });
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "Ana's", "ana", null, EntryId: "e1"),
            new ChatHistoryMessage("m1", "assistant", "OK", null, null, EntryId: "e2"),
            new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e3", SentAs: "mine"),
            new ChatHistoryMessage("m2", "assistant", "OK", null, null, EntryId: "e4"));

        await FollowAndDrainAsync(topic);

        await Eventually.Until(() => MessagesFor(topic.TopicId).Any(m => m.Content == "Ana's"), "Ana's turn to be drawn");
        MessagesFor(topic.TopicId).Select(m => m.EntryId).ShouldBe(["e1", "e2", "e3", "e4"]);
    }

    // The history can hold a reply before the wire of its own send brings it: the bubble is whole and named,
    // and the wire says nothing new of it. Drawn over, it lost its actions until the history was read again.
    [Fact]
    public async Task AReply_AReplyTheHistoryBroughtFirst_StaysNamed()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
        [
            new ChatMessageModel { Role = "user", Content = "test", EntryId = "e1", IsKept = true },
            new ChatMessageModel { Role = "assistant", Content = "Apuntado.", MessageId = "m1", EntryId = "e2", IsKept = true }
        ]));
        var drawn = new List<(string Content, string? EntryId)>();
        using var drawing = _messagesStore.StateObservable.Subscribe(state =>
            drawn.AddRange(state.MessagesByTopic.GetValueOrDefault(topic.TopicId, [])
                .Where(m => m.MessageId == "m1").Select(m => (m.Content, m.EntryId))));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "Apun", MessageId = "m1" },
            new ChatStreamMessage { Content = "tado.", MessageId = "m1" });

        await FollowAndDrainAsync(topic);

        drawn.Distinct().ShouldBe([("Apuntado.", "e2")]);
    }

    [Fact]
    public async Task AReply_AnotherPersonRepeatingTheSameWords_IsDrawnAgain()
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

        await FollowAndDrainAsync(topic);

        MessagesFor(topic.TopicId).Count(m => m is { Role: "user", Content: "ok" }).ShouldBe(2);
    }

    [Fact]
    public async Task AReply_ThisPagesOwnMessageOnTheStream_IsNotDrawnTwice()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var sent = MessageSent.Of(new TurnRequest(topic.TopicId, "sent-1", "hola"), "ana");
        _dispatcher.Dispatch(sent);
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "hola", UserMessage = new UserMessageInfo("ana", DateTimeOffset.UtcNow, "Ana", sent.SentAs) },
            new ChatStreamMessage { Content = "Hola.", MessageId = "m1" });

        await FollowAndDrainAsync(topic);

        MessagesFor(topic.TopicId).Select(m => m.Role).ShouldBe(["user", "assistant"]);
    }
}