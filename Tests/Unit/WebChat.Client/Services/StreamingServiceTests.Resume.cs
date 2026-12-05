using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.Services;

public sealed partial class StreamingServiceTests
{
    [Fact]
    public async Task TryStartResumeStreamAsync_OnlyUpdatesTimestampIfNewContent()
    {
        var topic = CreateTopic();
        topic.LastMessageAt = new DateTime(2024, 1, 1);
        _dispatcher.Dispatch(new AddTopic(topic));
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, [
            new ChatMessageModel { Role = "assistant", Content = "Known" }
        ]));
        var existingMessage = new ChatMessageModel { Role = "assistant", Content = "Known" };
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" }
        );

        await ResumeAndDrainAsync(topic, existingMessage, "msg-1");

        _topicService.SavedTopics.ShouldBeEmpty();
    }

    [Fact]
    // When the topic was last written to is not the client's to say.
    public async Task TryStartResumeStreamAsync_WithNewContent_MarksTheViewedTopicRead()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _dispatcher.Dispatch(new SelectTopic(topic.TopicId));
        var existingMessage = new ChatMessageModel { Role = "assistant" };
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "New content", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" }
        );

        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage("msg-1", "assistant", "New content", null, null, EntryId: "e1"));

        await ResumeAndDrainAsync(topic, existingMessage, "msg-1");

        await Eventually.Until(() => _topicService.MarkedReadTopicIds.Count > 0, "the kept reply marked read");
        _topicService.MarkedReadTopicIds.ShouldBe([topic.TopicId]);
        _topicService.SavedTopics.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ExceptionKind.OperationCanceled, false, null)]
    [InlineData(ExceptionKind.TaskCanceled, false, null)]
    [InlineData(ExceptionKind.EmptyMessage, true, null)]
    [InlineData(ExceptionKind.InvalidOperation, true, "Something went wrong")]
    [InlineData(ExceptionKind.ContainsOperationCanceledText, true, null)]
    public async Task TryStartResumeStreamAsync_WithException_ClassifiesError(
        ExceptionKind kind, bool expectErrorMessage, string? expectedContent)
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var existingMessage = new ChatMessageModel { Role = "assistant", Content = "Partial" };
        _messagingService.SetExceptionToThrow(ExceptionFor(kind));

        await ResumeAndDrainAsync(topic, existingMessage, "msg-1");

        var messages = MessagesFor(topic.TopicId);
        if (expectErrorMessage)
        {
            if (expectedContent is not null)
            {
                messages.ShouldContain(m => m.IsError && m.Content == expectedContent);
            }
            else
            {
                messages.ShouldContain(m => m.IsError);
            }
        }
        else
        {
            messages.ShouldNotContain(m => m.IsError);
        }
    }

    [Theory]
    [InlineData(ErrorChunkKind.OperationCanceledText, false, null)]
    [InlineData(ErrorChunkKind.NonTransient, true, "Connection reset by peer")]
    public async Task TryStartResumeStreamAsync_WithErrorChunk_ClassifiesError(
        ErrorChunkKind kind, bool expectErrorMessage, string? expectedContent)
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var existingMessage = new ChatMessageModel { Role = "assistant", Content = "Partial" };
        _messagingService.EnqueueError(ErrorTextFor(kind));

        await ResumeAndDrainAsync(topic, existingMessage, "msg-1");

        var messages = MessagesFor(topic.TopicId);
        if (expectErrorMessage)
        {
            messages.ShouldContain(m => m.IsError && m.Content == expectedContent);
        }
        else
        {
            messages.ShouldNotContain(m => m.IsError);
        }
    }

    [Fact]
    public async Task TryStartResumeStreamAsync_WithNoActiveStream_ReturnsTrue()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));

        var existingMessage = new ChatMessageModel { Role = "assistant" };
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "Resumed", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" }
        );

        var result = await ResumeAndDrainAsync(topic, existingMessage, "msg-1");

        result.ShouldBeTrue();
        _streamingStore.State.StreamingTopics.Contains(topic.TopicId).ShouldBeFalse();
    }

    [Fact]
    public async Task TryStartResumeStreamAsync_ATopicAlreadyStreaming_IsRefusedALease()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));

        _messagingService.SetBlockUntilComplete(true);
        _messagingService.EnqueueContent("First response");
        var firstTask = _service.SendMessageAsync(topic, "first");

        _topicStreams.TryBeginResume(topic.TopicId).ShouldBeNull();

        _messagingService.UnblockCompletion();
        await firstTask;
    }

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

    [Fact]
    public async Task TryStartResumeStreamAsync_PreservesTheContentAlreadyStreamed()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var existingMessage = new ChatMessageModel { Role = "assistant", Content = "Existing" };

        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = " more content", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" }
        );

        await ResumeAndDrainAsync(topic, existingMessage, "msg-1");

        var messages = MessagesFor(topic.TopicId);
        messages.Count.ShouldBe(1);
        messages[0].Content.ShouldContain("Existing");
        messages[0].Content.ShouldContain("more content");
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
}