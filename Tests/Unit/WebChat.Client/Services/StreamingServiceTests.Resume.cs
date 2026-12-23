using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;

namespace Tests.Unit.WebChat.Client.Services;

public sealed partial class StreamingServiceTests
{
    // A resume takes no lock on purpose, so it can claim an idle topic while a send awaits its answer;
    // the reply it rebuilds is the one in flight.
    [Fact]
    public async Task SendMessageAsync_AResumeClaimedTheTopicDuringTheRoundTrip_LeavesTheResumedReplyAlone()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.HoldTheSendAnswer();
        _messagingService.EnqueueContent("the send's reply");
        var send = _service.SendMessageAsync(topic, "hello");

        var resumed = _topicStreams.TryBeginResume(topic.TopicId)!;
        var running = new TaskCompletionSource();
        _topicStreams.TryShowResumed(
            resumed,
            new ChatMessageModel { Role = "assistant", Content = "half written" },
            "msg-1").ShouldBeTrue();
        _topicStreams.Read(resumed, _ => running.Task);
        _messagingService.LetTheSendAnswer();
        await send;

        resumed.Append(new ChatStreamMessage { Content = " and the rest", MessageId = "msg-1" })
            .Message.Content.ShouldBe("half written and the rest");
        resumed.Completion.IsCompleted.ShouldBeFalse();
        running.SetResult();
    }

    // Only the send's own wire is sure to carry a refusal: it completes the stream before a claiming
    // resume opens its wire, and "Session not found" is never on the stream. A new conversation's first
    // message is this race (selecting the topic starts a resume).
    [Fact]
    public async Task SendMessageAsync_AResumeClaimedTheTopic_AndTheSendIsRefused_TheRefusalIsShownOnce()
    {
        const string refusal = "This device was signed out, so this message has not been answered.";
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.HoldTheSendAnswer();
        _messagingService.EnqueueError(refusal);
        var send = _service.SendMessageAsync(topic, "hello");

        var resumed = _topicStreams.TryBeginResume(topic.TopicId)!;
        _topicStreams.TryShowResumed(resumed, new ChatMessageModel { Role = "assistant" }, null).ShouldBeTrue();
        _topicStreams.Read(resumed, _ => Task.CompletedTask);
        _messagingService.LetTheSendAnswer();
        await send;

        await Eventually.Until(() => MessagesFor(topic.TopicId).Any(m => m.IsError), "the refusal to be shown");
        await Eventually.Settle();
        MessagesFor(topic.TopicId).Where(m => m.IsError).Select(m => m.Content).ShouldBe([refusal]);
        _toastStore.State.Toasts.Select(t => t.Message).ShouldBe([refusal]);
    }

    // A fast reply is over before a claiming resume (OnStreamStarted for this send, or the topic's
    // selection) opens its wire, which then carries nothing.
    [Fact]
    public async Task SendMessageAsync_AResumeClaimedTheTopic_AndItsWireOpenedTooLate_TheSendsReplyIsShown()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "hello", null, null, EntryId: "e1"),
            new ChatHistoryMessage("msg-1", "assistant", "the send's reply", null, null, EntryId: "e2"));
        var read = new List<ReplyReadOffTheSendsWire>();
        using var reading = _dispatcher.RegisterHandler<ReplyReadOffTheSendsWire>(read.Add);
        _messagingService.HoldTheSendAnswer();
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "the send's reply", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = topic.TopicId });
        var send = _service.SendMessageAsync(topic, "hello");

        var resumed = _topicStreams.TryBeginResume(topic.TopicId)!;
        _topicStreams.TryShowResumed(resumed, new ChatMessageModel { Role = "assistant" }, null).ShouldBeTrue();
        _topicStreams.Read(resumed, _ => Task.CompletedTask);
        _messagingService.LetTheSendAnswer();
        await send;
        resumed.Complete();

        await Eventually.Until(
            () => MessagesFor(topic.TopicId).Any(m => m is { Content: "the send's reply", EntryId: "e2" }),
            "the send's reply to be shown and named, so its bubble has its actions");
        await Eventually.Settle();
        MessagesFor(topic.TopicId).Count(m => m.Content == "the send's reply").ShouldBe(1);

        // Whoever follows the reply rather than draws it is told it was read whole, off this wire.
        var whole = read.ShouldHaveSingleItem();
        whole.TopicId.ShouldBe(topic.TopicId);
        whole.Messages.Select(m => m.Content).ShouldBe(["the send's reply"]);
    }

    [Fact]
    public async Task SendMessageAsync_AResumeClaimedTheTopic_AndReadTheTurn_TheReplyIsShownOnce()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.HoldTheSendAnswer();
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "the reply", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = topic.TopicId });
        var send = _service.SendMessageAsync(topic, "hello");

        var resumed = _topicStreams.TryBeginResume(topic.TopicId)!;
        _topicStreams.TryShowResumed(resumed, new ChatMessageModel { Role = "assistant" }, null).ShouldBeTrue();
        _topicStreams.Read(resumed, _ => Task.CompletedTask);
        _messagingService.LetTheSendAnswer();
        await send;
        resumed.Append(new ChatStreamMessage { Content = "the reply", MessageId = "msg-1" });
        resumed.Complete();

        await Eventually.Until(() => MessagesFor(topic.TopicId).Any(m => m.Content == "the reply"), "the reply to be shown");
        await Eventually.Settle();
        MessagesFor(topic.TopicId).Count(m => m.Content == "the reply").ShouldBe(1);
    }

    // A resumed wire opens with the people's messages already drawn from the stream's state; taking one as
    // new split the reply (a phone opening a topic mid-reply lost its first 3,000 characters).
    [Fact]
    public async Task TryStartResumeStreamAsync_AMessageThePageShowsAlready_LeavesTheReplyWhole()
    {
        var topic = CreateTopic();
        var asked = new ChatMessageModel { Role = "user", Content = "Cuéntame la historia del gazpacho.", SenderId = "ana" };
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, [asked]));

        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = asked.Content, UserMessage = new UserMessageInfo("ana", null, "Ana", "desktop-send") },
            new ChatStreamMessage { Content = " y siguió.", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });

        await ResumeAndDrainAsync(topic, new ChatMessageModel { Role = "assistant", Content = "Empezó en Al-Ándalus" }, "msg-1");

        MessagesFor(topic.TopicId).Select(m => (m.Role, m.Content)).ShouldBe(
            [("user", asked.Content), ("assistant", "Empezó en Al-Ándalus y siguió.")]);
    }

    // The history can bring a reply before the wire does: the read naming a stopped turn asks again while
    // the turn after it runs, and a wire takes a round trip to open. Its bubble is whole then, and what the
    // wire says of it again adds nothing ("You answered: YesYou answered: Yes").
    [Fact]
    public async Task TryReadResumedStreamAsync_AReplyTheHistoryBroughtFirst_IsSaidOnce()
    {
        var topic = CreateTopic();
        var call = new ToolCallStep { CallId = "c1", Name = "ask" };
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
        [
            new ChatMessageModel { Role = "user", Content = "Ask me.", EntryId = "e1" },
            new ChatMessageModel { Role = "assistant", MessageId = "m1", Tools = [call] }
        ]));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "Ask me.", null, null, EntryId: "e1"),
            new ChatHistoryMessage("m2", "assistant", "You answered: Yes", null, null, EntryId: "e2"));
        await _service.CatchUpWithHistoryAsync(topic);
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Tools = [call with { Result = "Yes" }], MessageId = "m1" },
            new ChatStreamMessage { Content = "You answered: ", MessageId = "m2" },
            new ChatStreamMessage { Content = "Yes", MessageId = "m2" },
            new ChatStreamMessage { IsComplete = true, MessageId = "m2" });

        await ResumeAndDrainAsync(topic, new ChatMessageModel { Role = "assistant" }, "m1");

        MessagesFor(topic.TopicId).Select(m => m.Content).ShouldBe(["Ask me.", "", "You answered: Yes"]);
    }
}