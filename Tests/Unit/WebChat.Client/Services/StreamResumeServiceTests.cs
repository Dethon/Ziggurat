using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Question;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.Services;

public sealed class StreamResumeServiceTests : IDisposable
{
    private readonly FakeChatMessagingService _messagingService = new();
    private readonly FakeTopicService _topicService = new();
    private readonly FakeApprovalService _approvalService = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly StreamingStore _streamingStore;
    private readonly ToastStore _toastStore;
    private readonly TopicStreams _topicStreams;
    private readonly StreamResumeService _resumeService;

    public StreamResumeServiceTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);
        _toastStore = new ToastStore(_dispatcher);
        _topicStreams = new TopicStreams(_dispatcher, _messagesStore);
        _resumeService = new StreamResumeService(
            _messagingService,
            _approvalService,
            _dispatcher,
            _topicStreams,
            _topicsStore,
            _messagesStore,
            new ConversationReads(
                _dispatcher, _topicService, _topicsStore, _messagesStore, new FakePageVisibility(), NullLogger<ConversationReads>.Instance),
            NullLogger<StreamResumeService>.Instance);
    }

    public void Dispose()
    {
        _topicsStore.Dispose();
        _messagesStore.Dispose();
        _streamingStore.Dispose();
        _toastStore.Dispose();
    }

    private StoredTopic CreateTopic(string? topicId = null)
    {
        var id = topicId ?? Guid.NewGuid().ToString();
        var topic = new StoredTopic
        {
            TopicId = id,
            ChatId = (Math.Abs(id.GetHashCode()) % 10000) + 1000,
            ThreadId = (Math.Abs(id.GetHashCode()) % 10000) + 2000,
            AgentId = "test-agent",
            Name = "Test Topic",
            CreatedAt = DateTime.UtcNow
        };
        _dispatcher.Dispatch(new AddTopic(topic));
        return topic;
    }

    // A page that has been away reads the conversation again whatever the hub says of its reply, so it is asked
    // for with the rest and not a round trip later.
    [Fact]
    public async Task TryResumeStreamAsync_HavingBeenAway_AsksForTheConversationWithWhereItsReplyIs()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", [new ChatMessageModel { Role = "user", Content = "Existing" }]));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage("1", "user", "Existing", null, null), new ChatHistoryMessage("2", "assistant", "Said since", null, null));
        _messagingService.StreamStateGate = new TaskCompletionSource();

        var resuming = _resumeService.TryResumeStreamAsync(topic, wasAway: true);
        _topicService.HistoryReads.ShouldBe(1);
        _messagingService.StreamStateGate.SetResult();
        await resuming;

        _topicService.HistoryReads.ShouldBe(1);
        _messagesStore.State.MessagesByTopic["topic-1"].Select(m => m.Content).ShouldBe(["Existing", "Said since"]);
    }

    #region Resume Guard Tests

    // The topic's own stream owns it: the buffer a resume would rebuild from is not laid over it.
    [Fact]
    public async Task TryResumeStreamAsync_ATopicAlreadyStreaming_ProcessesNoBuffer()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _topicStreams.TryShowResumed(
            _topicStreams.TryBeginResume("topic-1")!, new ReplyResumed("topic-1", new StreamState(true, [], "", null, null)));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [new ChatStreamMessage { Content = "buffered" }],
            "msg-1",
            "prompt",
            null));

        await _resumeService.TryResumeStreamAsync(topic);

        var streaming = _streamingStore.State.StreamingByTopic.GetValueOrDefault("topic-1");
        (streaming?.HasContent ?? false).ShouldBeFalse();
    }

    #endregion

    #region History Loading Tests

    [Theory]
    [InlineData(false)] // No existing messages → should load from history.
    [InlineData(true)]  // Existing messages → should keep them, not reload from history.
    public async Task TryResumeStreamAsync_LoadsHistoryOnlyWhenMessagesAreEmpty(bool hasExistingMessages)
    {
        var topic = CreateTopic(topicId: "topic-1");
        if (hasExistingMessages)
        {
            _dispatcher.Dispatch(new MessagesLoaded("topic-1", [
                new ChatMessageModel { Role = "user", Content = "Existing" }
            ]));
            _topicService.SetHistory(topic.ChatId, topic.ThreadId,
                new ChatHistoryMessage("1", "user", "Different content", null, null));
        }
        else
        {
            _topicService.SetHistory(topic.ChatId, topic.ThreadId,
                new ChatHistoryMessage("1", "user", "Hello", null, null),
                new ChatHistoryMessage("2", "assistant", "Hi", null, null));
        }
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [
                new ChatStreamMessage { Content = "new content", MessageId = "msg-1" },
                new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" }
            ],
            "msg-1",
            null,
            null));

        await _resumeService.TryResumeStreamAsync(topic);

        var messages = _messagesStore.State.MessagesByTopic.GetValueOrDefault("topic-1") ?? [];
        if (hasExistingMessages)
        {
            // Existing messages preserved; history NOT used to replace them.
            messages.ShouldContain(m => m.Content == "Existing");
        }
        else
        {
            // History was loaded — both history entries are present.
            messages.Count.ShouldBeGreaterThanOrEqualTo(2);
        }
    }

    // The device's copy from the last visit is on screen and is not the hub's: a resume that built on it
    // drew the reply over a conversation as old as the visit, and marked the result as read.
    [Fact]
    public async Task TryResumeStreamAsync_OverTheDevicesCopy_ReadsTheConversationFromTheHub()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new ConversationRestored("topic-1", [new ChatMessageModel { Role = "user", Content = "as kept" }]));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage("1", "user", "as the hub has it", null, null));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [
                new ChatStreamMessage { Content = "new content", MessageId = "msg-1" },
                new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" }
            ],
            "msg-1",
            null,
            null));

        await _resumeService.TryResumeStreamAsync(topic);

        var messages = _messagesStore.State.MessagesByTopic["topic-1"];
        messages.ShouldContain(m => m.Content == "as the hub has it");
        messages.ShouldNotContain(m => m.Content == "as kept");
        _messagesStore.State.RestoredTopics.ShouldBeEmpty();
    }

    // With no reply running, the copy is replaced all the same, whatever is on it: what the person sent in
    // the visit it is from carries its send's id as well, and is the copy.
    [Fact]
    public async Task TryResumeStreamAsync_OverTheDevicesCopyWithNothingInFlight_DrawsTheHubsConversation()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new ConversationRestored("topic-1",
            [new ChatMessageModel { Role = "user", Content = "as kept", CorrelationId = "sent-then", EntryId = "e-1" }]));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage("1", "user", "as the hub has it", null, null));

        await _resumeService.TryResumeStreamAsync(topic);

        _messagesStore.State.MessagesByTopic["topic-1"].Single().Content.ShouldBe("as the hub has it");
        _messagesStore.State.RestoredTopics.ShouldBeEmpty();
        _topicStreams.Snapshot("topic-1").HasStream.ShouldBeFalse();
    }

    // A page back from an interruption reads the open conversation again, a turn it never heard of with it.
    // A picture sent before the connection dropped is part of that history: without it, backgrounding the
    // app on a phone quietly stripped the thumbnails until a full refresh.
    [Fact]
    public async Task TryResumeStreamAsync_AfterThePageWasAway_DrawsTheHubsConversation_AttachmentsIncluded()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", [new ChatMessageModel { Role = "user", Content = "look" }]));
        var picture = new AttachmentReference
        { Id = "att-1", FileName = "cat.png", MediaType = "image/png", SizeBytes = 1234 };
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage("m-1", "user", "look", "u-1", DateTimeOffset.UnixEpoch, [picture]),
            new ChatHistoryMessage("m-2", "assistant", "a cat", null, DateTimeOffset.UnixEpoch));

        await _resumeService.TryResumeStreamAsync(topic, wasAway: true);

        var messages = _messagesStore.State.MessagesByTopic["topic-1"];
        messages.Select(m => m.Content).ShouldBe(["look", "a cat"]);
        messages[0].Attachments!.Single().ShouldBe(picture);
    }

    // Marta, granted every topic, had Nico's private one open when the grant was withdrawn: the renewed
    // connection's list no longer had it and the hub refused its history, but it stayed on her screen.
    // A topic the hub says does not exist for this person is closed, as a delete closes it.
    [Fact]
    public async Task TryResumeStreamAsync_AfterThePageWasAway_OfATopicNoLongerThisPersons_ClosesIt()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", [new ChatMessageModel { Role = "user", Content = "Nico's" }]));
        _dispatcher.Dispatch(new SelectTopic(topic.TopicId));
        _topicService.ThrowOnGetHistory = new HubException(
            $"An unexpected error occurred invoking 'GetHistory' on the server. HubException: {TopicRefusals.NoSuchConversation}");

        await _resumeService.TryResumeStreamAsync(topic, wasAway: true);

        _topicsStore.State.SelectedTopic.ShouldBeNull();
        _topicsStore.State.Find("topic-1").ShouldBeNull();
        _messagesStore.State.MessagesByTopic.ShouldNotContainKey("topic-1");
        _topicStreams.Snapshot("topic-1").HasStream.ShouldBeFalse();
    }

    #endregion

    // The wire is opened saying what of the stream the page just drew, so it starts with the rest:
    // Carlos, opening a topic mid-reply, lost the 34 characters written between reading the state and
    // opening the wire.
    [Fact]
    public async Task TryResumeStreamAsync_OpensTheWireSayingWhatItDrewFromTheState()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _messagingService.SetStreamState("topic-1", new StreamState(
            true, [new ChatStreamMessage { Content = "Se llam", MessageId = "msg-1" }], "msg-1", null, null));

        await _resumeService.TryResumeStreamAsync(topic);

        _messagingService.LastResumeSeen.ShouldBe(new StreamSeen(1, [new SeenMessage("msg-1", 7, 0, 0)]),
            new StreamSeenComparer());
    }

    private sealed class StreamSeenComparer : IEqualityComparer<StreamSeen?>
    {
        public bool Equals(StreamSeen? x, StreamSeen? y) =>
            x is not null && y is not null && x.Count == y.Count && x.Messages.SequenceEqual(y.Messages);

        public int GetHashCode(StreamSeen? obj) => obj?.Count ?? 0;
    }

    #region Prompt Handling Tests

    [Fact]
    public async Task TryResumeStreamAsync_AddsPromptIfNotInHistory()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", [
            new ChatMessageModel { Role = "assistant", Content = "Previous response" }
        ]));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [
                new ChatStreamMessage { Content = "response", MessageId = "msg-1" },
                new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" }
            ],
            "msg-1",
            "New user prompt",
            null));

        await _resumeService.TryResumeStreamAsync(topic);

        var messages = _messagesStore.State.MessagesByTopic.GetValueOrDefault("topic-1") ?? [];
        messages.ShouldContain(m => m.Role == "user" && m.Content == "New user prompt");
    }

    #endregion

    #region Approval Handling Tests

    [Fact]
    public async Task TryResumeStreamAsync_WithPendingApproval_SetsApprovalRequest()
    {
        var topic = CreateTopic(topicId: "topic-1");
        using var approvalStore = new ApprovalStore(_dispatcher);
        var approval = new ToolApprovalRequestMessage("approval-1", []);
        _approvalService.SetPendingApproval("topic-1", approval);
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [new ChatStreamMessage { Content = "waiting", MessageId = "msg-1" }],
            "msg-1",
            null,
            null));

        // Need to consume the stream
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "done", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });

        // The pending approval may be cleared once the stream completes, so capture it as it is set:
        // resume must surface the server-side pending approval (ShowApproval) for the reconnecting
        // client, otherwise the user is left with an invisible, un-answerable tool prompt.
        ToolApprovalRequestMessage? shown = null;
        string? shownTopic = null;
        using var subscription = approvalStore.StateObservable.Subscribe(s =>
        {
            if (s.CurrentRequest is not null)
            {
                shown = s.CurrentRequest;
                shownTopic = s.TopicId;
            }
        });

        await _resumeService.TryResumeStreamAsync(topic);

        shown.ShouldBe(approval);
        shownTopic.ShouldBe("topic-1");
    }

    // A question asked while no page had the conversation open has no stream to arrive on, and one
    // answered while this page was away told it nothing: the hub's list is asked for even with no
    // reply in flight, and is the whole truth about the topic's cards.
    [Fact]
    public async Task TryResumeStreamAsync_WithNothingInFlight_StillDrawsTheQuestionsTheTopicWaitsOn()
    {
        var topic = CreateTopic(topicId: "topic-1");
        using var questions = new QuestionStore(_dispatcher);
        _dispatcher.Dispatch(new ShowQuestion("topic-1", new QuestionAskedMessage("answered-while-away", "Old?")));
        _approvalService.PendingQuestions["topic-1"] = [new QuestionAskedMessage("q1", "Which jam?", ["Plum"], "fran")];

        await _resumeService.TryResumeStreamAsync(topic);

        questions.State.Pending.ShouldHaveSingleItem().Asked.QuestionId.ShouldBe("q1");
    }

    [Fact]
    public async Task TryResumeStreamAsync_TheQuestionsCouldNotBeRead_LeavesTheCardsAsTheyWere()
    {
        var topic = CreateTopic(topicId: "topic-1");
        using var questions = new QuestionStore(_dispatcher);
        _dispatcher.Dispatch(new ShowQuestion("topic-1", new QuestionAskedMessage("q1", "Which jam?")));
        _approvalService.NotLive = true;

        await _resumeService.TryResumeStreamAsync(topic);

        questions.State.Pending.ShouldHaveSingleItem();
    }

    // The same for approvals, which the stream carries no better: one asked as no reply streamed, and one answered
    // or ended since.
    [Fact]
    public async Task TryResumeStreamAsync_WithNothingInFlight_StillDrawsTheApprovalsTheTopicWaitsOn()
    {
        var topic = CreateTopic(topicId: "topic-1");
        using var approvals = new ApprovalStore(_dispatcher);
        _dispatcher.Dispatch(new ShowApproval("topic-1", new ToolApprovalRequestMessage("answered-while-away", [])));
        _approvalService.SetPendingApproval("topic-1", new ToolApprovalRequestMessage("approval-1", []));

        await _resumeService.TryResumeStreamAsync(topic);

        approvals.State.Pending.ShouldHaveSingleItem().Request.ApprovalId.ShouldBe("approval-1");
    }

    // An approval can be answered from another browser, or time out, while this one is away.
    // Resume is when this client finds out, so a prompt the server no longer lists has to come
    // down — nothing else ever takes it off the screen.
    [Fact]
    public async Task TryResumeStreamAsync_TheApprovalWasResolvedWhileAway_TakesThePromptDown()
    {
        var topic = CreateTopic(topicId: "topic-1");
        using var approvalStore = new ApprovalStore(_dispatcher);
        _dispatcher.Dispatch(new ShowApproval("topic-1", new ToolApprovalRequestMessage("approval-1", [])));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [new ChatStreamMessage { Content = "waiting", MessageId = "msg-1" }],
            "msg-1",
            null,
            null));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });

        await _resumeService.TryResumeStreamAsync(topic);

        approvalStore.State.CurrentRequest.ShouldBeNull();
    }

    #endregion

    #region Buffer Rebuild Tests

    [Fact]
    public async Task TryResumeStreamAsync_RebuildsFromBuffer()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [new ChatStreamMessage { Content = "buffered content", MessageId = "msg-1" }],
            "msg-1",
            null,
            null));

        // The resumed stream stays open, the way a stream worth resuming does: the buffer is
        // replayed into a topic that is streaming, which is what makes the replay show up.
        _messagingService.SetBlockUntilComplete(true);
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = " more content", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });

        await _resumeService.TryResumeStreamAsync(topic);

        // Buffered content is dispatched as a StreamChunk (streaming store),
        // not finalized into messages store — the live stream does that asynchronously.
        var streaming = _streamingStore.State.StreamingByTopic.GetValueOrDefault("topic-1");
        streaming.ShouldNotBeNull();
        streaming.Content.ShouldContain("buffered content");
        _messagingService.UnblockCompletion();
    }

    // The state and the history are two reads, and a reply can end and be kept between them while another
    // turn keeps the stream open: the history's bubble is whole, and the rest the wire brings is on it.
    [Fact]
    public async Task TryResumeStreamAsync_TheReplyWasKeptAfterItsStateWasRead_StaysWhole()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _messagingService.SetStreamState("topic-1", new StreamState(
            true, [new ChatStreamMessage { Content = "Había una ", MessageId = "msg-1" }], "msg-1", "Cuenta.", null));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "Cuenta.", null, null, EntryId: "e1"),
            new ChatHistoryMessage("msg-1", "assistant", "Había una vez.", null, null, EntryId: "e2"));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "vez.", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });

        await _resumeService.TryResumeStreamAsync(topic);
        await (_topicStreams.Snapshot("topic-1").Completion ?? Task.CompletedTask);

        _messagesStore.State.MessagesByTopic["topic-1"].Select(m => m.Content).ShouldBe(["Cuenta.", "Había una vez."]);
    }

    // The page can hold the half of a message its last reader drew before it broke off, and the stream has
    // all of it: the rest goes on the bubble. Drawn as a message of its own, only what the wire brought after
    // the resume was left of it.
    [Fact]
    public async Task TryResumeStreamAsync_TheMessageBeingWrittenIsHalfOnThePage_GoesOnInItsBubble()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "Cuenta.", CorrelationId = "c1" },
            new ChatMessageModel { Role = "assistant", Content = "Había una ", MessageId = "msg-1" }
        ]));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [
                new ChatStreamMessage { Content = "Cuenta.", UserMessage = new UserMessageInfo("ana", null, "Ana", "c1") },
                new ChatStreamMessage { Content = "Había una vez ", MessageId = "msg-1", SequenceNumber = 1 }
            ],
            "msg-1", "Cuenta.", "ana"));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "en Cádiz.", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });
        _messagingService.SetBlockUntilComplete(true);

        await _resumeService.TryResumeStreamAsync(topic);

        _messagesStore.State.MessagesByTopic["topic-1"].Select(m => m.Content).ShouldBe(["Cuenta.", "Había una vez "]);
        _streamingStore.State.StreamingByTopic["topic-1"].HasContent.ShouldBeFalse();

        var ended = _topicStreams.Snapshot("topic-1").Completion ?? Task.CompletedTask;
        _messagingService.UnblockCompletion();
        await ended;

        _messagesStore.State.MessagesByTopic["topic-1"].Select(m => m.Content)
            .ShouldBe(["Cuenta.", "Había una vez en Cádiz."]);
    }

    // The same half, of a message the reply has left behind since: the next one is being written.
    [Fact]
    public async Task TryResumeStreamAsync_AMessageHalfOnThePageAndFinishedSince_IsDrawnWhole()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "Cuenta.", CorrelationId = "c1" },
            new ChatMessageModel { Role = "assistant", Content = "Había una ", MessageId = "msg-1", Tools = [TestTools.Call("t1")] }
        ]));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [
                new ChatStreamMessage { Content = "Cuenta.", UserMessage = new UserMessageInfo("ana", null, "Ana", "c1") },
                new ChatStreamMessage
                {
                    Content = "Había una vez.", MessageId = "msg-1", SequenceNumber = 1,
                    Tools = [TestTools.Call("t1").Merge(TestTools.Answer("t1"))]
                },
                new ChatStreamMessage { Content = "Y otra", MessageId = "msg-2", SequenceNumber = 2 }
            ],
            "msg-2", "Cuenta.", "ana"));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = " vez.", MessageId = "msg-2" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-2" });

        await _resumeService.TryResumeStreamAsync(topic);
        await (_topicStreams.Snapshot("topic-1").Completion ?? Task.CompletedTask);

        var messages = _messagesStore.State.MessagesByTopic["topic-1"];
        messages.Select(m => m.Content).ShouldBe(["Cuenta.", "Había una vez.", "Y otra vez."]);
        messages[1].Tools.ShouldNotBeNull().Single().HasAnswered.ShouldBeTrue();
    }

    // The first words of a reply are often words an earlier one says too. Taken for that one's, they were
    // left off, and the reply was drawn from the middle of its first sentence.
    [Fact]
    public async Task TryResumeStreamAsync_AReplyBeginningWithWordsAnEarlierOneSaid_KeepsThem()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "Cuenta.", EntryId = "e1", IsKept = true },
            new ChatMessageModel { Role = "assistant", Content = "Había una vez.", MessageId = "msg-0", EntryId = "e2", IsKept = true },
            new ChatMessageModel { Role = "user", Content = "Otra.", CorrelationId = "c2" }
        ]));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [
                new ChatStreamMessage { Content = "Otra.", UserMessage = new UserMessageInfo("ana", null, "Ana", "c2") },
                new ChatStreamMessage { Content = "Había", MessageId = "msg-1", SequenceNumber = 1 }
            ],
            "msg-1", "Otra.", "ana"));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = " dos.", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });

        await _resumeService.TryResumeStreamAsync(topic);
        await (_topicStreams.Snapshot("topic-1").Completion ?? Task.CompletedTask);

        _messagesStore.State.MessagesByTopic["topic-1"][^1].Content.ShouldBe("Había dos.");
    }

    // The person can send while the resume reads the conversation: the send reads it too, and draws the
    // message on it. The resume's own read, back later, holds nothing of that message.
    [Fact]
    public async Task TryResumeStreamAsync_AMessageSentWhileItReadTheConversation_StaysOnThePage()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new ConversationRestored("topic-1", [new ChatMessageModel { Role = "user", Content = "as kept" }]));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "earlier", null, null, EntryId: "e1"));
        _topicService.HistoryGate = new TaskCompletionSource();
        _messagingService.SetStreamState("topic-1", new StreamState(
            true, [new ChatStreamMessage { Content = "Somebody's reply", MessageId = "msg-1" }], "msg-1", null, null));
        var resuming = _resumeService.TryResumeStreamAsync(topic);
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "earlier", EntryId = "e1", IsKept = true },
            new ChatMessageModel { Role = "user", Content = "sent meanwhile", CorrelationId = "c2" }
        ]));

        _topicService.HistoryGate.SetResult();
        await resuming;
        await (_topicStreams.Snapshot("topic-1").Completion ?? Task.CompletedTask);

        _messagesStore.State.MessagesByTopic["topic-1"].Select(m => m.Content).ShouldContain("sent meanwhile");
    }

    // A hub older than this page has no such read. Its refusal says nothing about the cards and must
    // not end the resume: the running reply would be drawn as over.
    [Fact]
    public async Task TryResumeStreamAsync_AHubThatRefusesTheQuestionsRead_StillFollowsTheRunningReply()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
        _approvalService.RefusesQuestionReads = true;
        _messagingService.SetStreamState("topic-1", new StreamState(
            true, [new ChatStreamMessage { Content = "buffered content", MessageId = "msg-1" }], "msg-1", null, null));
        _messagingService.SetBlockUntilComplete(true);

        await _resumeService.TryResumeStreamAsync(topic);

        _streamingStore.State.StreamingByTopic.GetValueOrDefault("topic-1").ShouldNotBeNull()
            .Content.ShouldContain("buffered content");
        _messagingService.UnblockCompletion();
    }

    #endregion

    #region Streaming Lifecycle Tests

    [Fact]
    public async Task TryResumeStreamAsync_OnComplete_StopsResumingAndStreaming()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [new ChatStreamMessage { Content = "content", MessageId = "msg-1" }],
            "msg-1",
            null,
            null));

        _messagingService.EnqueueMessages(
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });

        await _resumeService.TryResumeStreamAsync(topic);

        _topicStreams.Snapshot("topic-1").HasStream.ShouldBeFalse();
        _streamingStore.State.StreamingTopics.Contains("topic-1").ShouldBeFalse();
    }

    #endregion

    #region Exception Handling Tests

    [Fact]
    public async Task TryResumeStreamAsync_OnException_LeavesTheTopicIdle()
    {
        var topic = CreateTopic(topicId: "topic-1");
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
        _messagingService.SetStreamState("topic-1", new StreamState(
            true,
            [new ChatStreamMessage { Content = "content", MessageId = "msg-1" }],
            "msg-1",
            null,
            null));

        _messagingService.EnqueueError("Stream error");

        await _resumeService.TryResumeStreamAsync(topic);

        _topicStreams.Snapshot("topic-1").HasStream.ShouldBeFalse();
    }

    #endregion

    // Told another person's turn started, a page finds it already over by the time it asks — the stream
    // gone, nothing to follow — and drew none of it: the history it holds goes in where it belongs.
    [Fact]
    public async Task TryResumeStreamAsync_ToldOfATurnAlreadyOver_DrawsItFromTheHistory()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
            [new ChatMessageModel { Role = "user", Content = "earlier", EntryId = "e1" }]));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "earlier", null, null, EntryId: "e1"),
            new ChatHistoryMessage(null, "user", "Ana's", "ana", null, EntryId: "e2"),
            new ChatHistoryMessage("r1", "assistant", "OK", null, null, EntryId: "e3"));

        await _resumeService.FollowAsync(topic, started: 1);

        await Eventually.Until(
            () => _messagesStore.State.MessagesByTopic[topic.TopicId].Any(m => m.Content == "Ana's"), "Ana's turn to be drawn");
        _messagesStore.State.MessagesByTopic[topic.TopicId].Select(m => m.EntryId).ShouldBe(["e1", "e2", "e3"]);
    }

    // It ended all the same: unread on the person's other devices, and its row without the reply, if nobody said so.
    [Fact]
    public async Task AReplyOverBeforeItIsFollowed_IsReadAndItsRowRefreshed_AsAnyThatEnds()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _dispatcher.Dispatch(new SelectTopic(topic.TopicId));
        var refreshed = 0;
        using var counting = _dispatcher.RegisterHandler<RefreshTopicList>(_ => Interlocked.Increment(ref refreshed));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "hello", "fran", null, EntryId: "e1"),
            new ChatHistoryMessage("r1", "assistant", "Hi", null, null, EntryId: "e2"));

        await _resumeService.FollowAsync(topic, started: 1);

        await Eventually.Until(() => Volatile.Read(ref refreshed) == 1, "the topic's row to be read again");
        _topicService.MarkedReadTopicIds.ShouldBe([topic.TopicId]);
    }
}