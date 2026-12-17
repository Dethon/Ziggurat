using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Question;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.Services;

public sealed partial class StreamingServiceTests
{
    [Fact]
    public async Task SendMessageAsync_OnComplete_StopsStreamingAndMarksTheViewedTopicRead()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _dispatcher.Dispatch(new SelectTopic(topic.TopicId));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "Done", MessageId = "m1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "m1" });
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e1"),
            new ChatHistoryMessage("m1", "assistant", "Done", null, null, EntryId: "e2"));

        await SendAndDrainAsync(topic);

        _streamingStore.State.StreamingTopics.Contains(topic.TopicId).ShouldBeFalse();
        await Eventually.Until(() => _topicService.MarkedReadTopicIds.Count > 0, "the kept reply marked read");
        _topicService.MarkedReadTopicIds.ShouldBe([topic.TopicId]);
        _topicService.SavedTopics.ShouldBeEmpty();
    }

    // The conversation is open, on a page behind another app: the reply that ends there has been seen by
    // nobody, and read at the hub it lost its badge and its notification on the person's other devices.
    [Fact]
    public async Task SendMessageAsync_OnComplete_OnAPageNobodyIsLookingAt_LeavesItUnread()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _dispatcher.Dispatch(new SelectTopic(topic.TopicId));
        _pageVisibility.Hidden = true;
        var settled = 0;
        using var refreshed = _dispatcher.RegisterHandler<RefreshTopicList>(_ => Interlocked.Increment(ref settled));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "Done", MessageId = "m1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "m1" });
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "test", null, null, EntryId: "e1"),
            new ChatHistoryMessage("m1", "assistant", "Done", null, null, EntryId: "e2"));

        await SendAndDrainAsync(topic);

        // The list is asked for again once the read has been decided.
        await Eventually.Until(() => Volatile.Read(ref settled) > 0, "the reply's end to settle");
        _topicService.MarkedReadTopicIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task SendMessageAsync_OnComplete_ForATopicNobodyIsLookingAt_LeavesItUnread()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.EnqueueContent("Done");

        await SendAndDrainAsync(topic);

        _topicService.MarkedReadTopicIds.ShouldBeEmpty();
    }

    // What a page makes of a chunk carrying only a kind it does not know (a question, to a page from
    // before questions): under the id of the message being written it is that message growing by
    // nothing. This is why the hub stamps such a chunk with the stream's current id.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendMessageAsync_AChunkOfAKindThePageDoesNotKnow_DrawsNothingAndClosesNothing(bool underTheCurrentId)
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "Let me ask. ", MessageId = "m1" },
            new ChatStreamMessage { Tools = [TestTools.Call("c1")], MessageId = "m1" },
            new ChatStreamMessage { MessageId = underTheCurrentId ? "m1" : null },
            new ChatStreamMessage { Tools = [TestTools.Answer("c1")], MessageId = "m1" },
            new ChatStreamMessage { Content = "Thanks.", MessageId = "m1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "m1" });

        await SendAndDrainAsync(topic);

        var message = MessagesFor(topic.TopicId).ShouldHaveSingleItem();
        message.Content.ShouldBe("Let me ask. Thanks.");
        message.Tools.ShouldNotBeNull().ShouldHaveSingleItem().Result.ShouldNotBeNull();
    }

    // The model's question is a card beside the reply: it is shown, and the message being written
    // goes on as one bubble around it.
    [Fact]
    public async Task SendMessageAsync_AQuestionOnTheStream_IsShownAsACard_AndIsNoPartOfTheReply()
    {
        var topic = CreateTopic();
        using var questions = new QuestionStore(_dispatcher);
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var asked = new QuestionAskedMessage("q1", "Which jam?", ["Plum", "Fig"], "fran");
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "Let me ask. ", MessageId = "m1" },
            new ChatStreamMessage { Question = asked, MessageId = "m1" },
            new ChatStreamMessage { Content = "Thanks.", MessageId = "m1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "m1" });

        await SendAndDrainAsync(topic);

        questions.State.Pending.ShouldHaveSingleItem().ShouldBe(new PendingQuestion(topic.TopicId, asked));
        MessagesFor(topic.TopicId).ShouldHaveSingleItem().Content.ShouldBe("Let me ask. Thanks.");
    }

    [Fact]
    public async Task SendMessageAsync_WithReasoning_AccumulatesCorrectly()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var messageId = Guid.NewGuid().ToString();
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Reasoning = "Thinking", MessageId = messageId },
            new ChatStreamMessage { Content = "Answer", MessageId = messageId },
            new ChatStreamMessage { IsComplete = true, MessageId = messageId }
        );

        await SendAndDrainAsync(topic);

        var messages = MessagesFor(topic.TopicId);
        messages.Count.ShouldBe(1);
        messages[0].Reasoning.ShouldBe("Thinking");
        messages[0].Content.ShouldBe("Answer");
    }

    [Fact]
    public async Task SendMessageAsync_AccumulatesToolCalls_FoldingEachAnswerIntoItsCall()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        var messageId = Guid.NewGuid().ToString();
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Tools = [TestTools.Call("c1")], MessageId = messageId },
            new ChatStreamMessage { Tools = [TestTools.Call("c2")], MessageId = messageId },
            new ChatStreamMessage { Tools = [TestTools.Answer("c1")], MessageId = messageId },
            new ChatStreamMessage { Content = "Result", MessageId = messageId },
            new ChatStreamMessage { IsComplete = true, MessageId = messageId }
        );

        await SendAndDrainAsync(topic);

        var tools = MessagesFor(topic.TopicId)[0].Tools!;
        tools.Select(t => t.CallId).ShouldBe(["c1", "c2"]);
        tools[0].Result.ShouldBe("found");
        tools[1].HasAnswered.ShouldBeFalse();
    }

    // The tool loop mints one answers id per turn.
    [Fact]
    public async Task SendMessageAsync_EveryRoundsAnswersUnderOneId_AnswerEachCall()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Reasoning = "first", MessageId = "gen-1" },
            new ChatStreamMessage { Tools = [TestTools.Call("c1")], MessageId = "gen-1" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c1")], MessageId = "tools" },
            new ChatStreamMessage { Reasoning = "second", MessageId = "gen-2" },
            new ChatStreamMessage { Tools = [TestTools.Call("c2")], MessageId = "gen-2" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c2")], MessageId = "tools" },
            new ChatStreamMessage { Tools = [TestTools.Call("c3")], MessageId = "gen-3" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c3")], MessageId = "tools" },
            new ChatStreamMessage { Content = "Done", MessageId = "gen-4" },
            new ChatStreamMessage { IsComplete = true, MessageId = "gen-4" });

        await SendAndDrainAsync(topic);

        var rows = global::WebChat.Client.Components.Chat.TurnLayout.Rows(MessagesFor(topic.TopicId));
        var calls = rows.Single(r => r.Role == "assistant").Activity!.Where(s => s.Tool is not null).Select(s => s.Tool!).ToList();
        calls.Select(c => (c.CallId, c.Name is not null, c.HasAnswered)).ShouldBe([("c1", true, true), ("c2", true, true), ("c3", true, true)]);
    }

    // The conversation summarised between two rounds is said as a mark on the round's last call, under the
    // answers id the stream last wrote: as the summary begins and again once it is written. The reply is
    // one row still, drawn as the work before the summary and the work since.
    [Fact]
    public async Task SendMessageAsync_AConversationSummarisedBetweenTwoRounds_SplitsTheRepliesActivityThere()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Tools = [TestTools.Call("c1")], MessageId = "gen-1" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c1")], MessageId = "tools" },
            new ChatStreamMessage { Tools = [new ToolCallStep { CallId = "c1", Compacted = new CompactionMark(900) }], MessageId = "tools" },
            new ChatStreamMessage { Tools = [new ToolCallStep { CallId = "c1", Compacted = new CompactionMark(900, 120) }], MessageId = "tools" },
            new ChatStreamMessage { Tools = [TestTools.Call("c2")], MessageId = "gen-2" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c2")], MessageId = "tools" },
            new ChatStreamMessage { Content = "Done", MessageId = "gen-3" },
            new ChatStreamMessage { IsComplete = true, MessageId = "gen-3" });

        await SendAndDrainAsync(topic);

        var reply = global::WebChat.Client.Components.Chat.TurnLayout.Rows(MessagesFor(topic.TopicId)).Single(r => r.Role == "assistant");
        var segments = global::WebChat.Client.Components.Chat.TurnLayout.Segments(reply.Activity!, "k", live: false, answered: true);
        segments.Select(s => (string.Join(",", s.Steps.Select(a => a.Tool!.CallId)), s.EndedBy)).ShouldBe(
            [("c1", new CompactionMark(900, 120)), ("c2", null)]);
        segments.SelectMany(s => s.Steps).ShouldAllBe(a => a.Tool!.Name != null && a.Tool.HasAnswered);
    }

    // A long reply steered mid-way, as a model that talks while it works writes it: reasoning under one id
    // and words with a call under the next, every round's answers under the turn's one answers id, the steer
    // written where the reply was cut, and the steered turn's answers under an id of its own. Each side of
    // the steer is a reply of its own: what was done before it with no answer, and what was done after it
    // with the answer.
    [Fact]
    public async Task SendMessageAsync_AReplySteeredBetweenItsRounds_IsTwoReplies_EachWithItsOwnStepsInOrder()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, [new ChatMessageModel { Role = "user", Content = "go" }]));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Reasoning = "plan", MessageId = "gen-1" },
            new ChatStreamMessage { Content = "Portrait works.", MessageId = "gen-2" },
            new ChatStreamMessage { Tools = [TestTools.Call("c1")], MessageId = "gen-2" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c1")], MessageId = "tools-1" },
            new ChatStreamMessage { Reasoning = "check", MessageId = "gen-3" },
            new ChatStreamMessage { Tools = [TestTools.Call("c2")], MessageId = "gen-3" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c2")], MessageId = "tools-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "gen-3" },
            new ChatStreamMessage { Content = "Before you continue", UserMessage = new UserMessageInfo("ana", null, "Ana") },
            new ChatStreamMessage { Reasoning = "rethink", MessageId = "gen-4" },
            new ChatStreamMessage { Tools = [TestTools.Call("c3")], MessageId = "gen-4" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c3")], MessageId = "tools-2" },
            new ChatStreamMessage { Reasoning = "rebuild", MessageId = "gen-5" },
            new ChatStreamMessage { Content = "A bigger change.", MessageId = "gen-6" },
            new ChatStreamMessage { Tools = [TestTools.Call("c4")], MessageId = "gen-6" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c4")], MessageId = "tools-2" },
            new ChatStreamMessage { Content = "Done", MessageId = "gen-7" },
            new ChatStreamMessage { IsComplete = true, MessageId = "gen-7" });

        await SendAndDrainAsync(topic);

        var rows = global::WebChat.Client.Components.Chat.TurnLayout.Rows(MessagesFor(topic.TopicId));
        rows.Select(r => (r.Role, r.Content, Did: string.Join(' ', (r.Activity ?? []).Select(s =>
                s.Tool is { } tool ? $"{tool.CallId}:{(tool.Name is not null && tool.HasAnswered ? "answered" : "open")}" : s.Text))))
            .ShouldBe(
            [
                ("user", "go", ""),
                ("assistant", "", "plan Portrait works. c1:answered check c2:answered"),
                ("user", "Before you continue", ""),
                ("assistant", "Done", "rethink c3:answered rebuild A bigger change. c4:answered")
            ]);
    }

    // A page that picked the reply up mid-turn drew the answers message from the buffer: replacing it
    // would leave every earlier call unanswered.
    [Fact]
    public async Task SendMessageAsync_AnAnswerUnderAnIdThePageDrewBeforeThisStream_AddsToIt()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
        [
            new ChatMessageModel { Role = "user", Content = "go" },
            new ChatMessageModel { Role = "assistant", MessageId = "gen-1", Tools = [TestTools.Call("c1")] },
            new ChatMessageModel { Role = "assistant", MessageId = "tools", Tools = [TestTools.Answer("c1")] }
        ]));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Tools = [TestTools.Call("c2")], MessageId = "gen-2" },
            new ChatStreamMessage { Tools = [TestTools.Answer("c2")], MessageId = "tools" },
            new ChatStreamMessage { Content = "Done", MessageId = "gen-3" },
            new ChatStreamMessage { IsComplete = true, MessageId = "gen-3" });

        await SendAndDrainAsync(topic);

        var rows = global::WebChat.Client.Components.Chat.TurnLayout.Rows(MessagesFor(topic.TopicId));
        rows.Single(r => r.Role == "assistant").Activity!.Select(s => (s.Tool!.CallId, s.Tool.HasAnswered))
            .ShouldBe([("c1", true), ("c2", true)]);
    }

    [Fact]
    public async Task SendMessageAsync_InterleavedMessageIds_PreservesAllContentPerMessage()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "First part ", MessageId = "msg-1" },
            new ChatStreamMessage { Tools = [TestTools.Call("tool_a")], MessageId = "msg-2" },
            new ChatStreamMessage { Content = "second part", MessageId = "msg-1" },
            new ChatStreamMessage { Content = "msg2 text", MessageId = "msg-2" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-2" });

        await SendAndDrainAsync(topic);

        var messages = MessagesFor(topic.TopicId);
        var msg1 = messages.FirstOrDefault(m => m.MessageId == "msg-1");
        var msg2 = messages.FirstOrDefault(m => m.MessageId == "msg-2");

        msg1.ShouldNotBeNull();
        msg1.Content.ShouldBe("First part second part");
        msg2.ShouldNotBeNull();
        msg2.Content.ShouldBe("msg2 text");
        msg2.Tools!.Single().CallId.ShouldBe("tool_a");
    }

    public enum TurnShape
    {
        MultiTurnContent,
        ReasoningOnlyThenContent,
        ToolCallsOnlyThenContent,
        EmptyOnly
    }

    public static TheoryData<TurnShape> TurnShapes => new()
    {
        TurnShape.MultiTurnContent,
        TurnShape.ReasoningOnlyThenContent,
        TurnShape.ToolCallsOnlyThenContent,
        TurnShape.EmptyOnly,
    };

    [Theory]
    [MemberData(nameof(TurnShapes))]
    public async Task SendMessageAsync_FinalizesEachTurn(TurnShape shape)
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        switch (shape)
        {
            case TurnShape.MultiTurnContent:
                _messagingService.EnqueueMessages(
                    new ChatStreamMessage { Content = "First turn", MessageId = "msg-1" },
                    new ChatStreamMessage { Content = "Second turn", MessageId = "msg-2" },
                    new ChatStreamMessage { IsComplete = true, MessageId = "msg-2" });
                break;
            case TurnShape.ReasoningOnlyThenContent:
                _messagingService.EnqueueMessages(
                    new ChatStreamMessage { Reasoning = "Thinking step", MessageId = "msg-1" },
                    new ChatStreamMessage { Content = "Final answer", MessageId = "msg-2" },
                    new ChatStreamMessage { IsComplete = true, MessageId = "msg-2" });
                break;
            case TurnShape.ToolCallsOnlyThenContent:
                _messagingService.EnqueueMessages(
                    new ChatStreamMessage { Tools = [TestTools.Call("search")], MessageId = "msg-1" },
                    new ChatStreamMessage { Content = "Found results", MessageId = "msg-2" },
                    new ChatStreamMessage { IsComplete = true, MessageId = "msg-2" });
                break;
            case TurnShape.EmptyOnly:
                _messagingService.EnqueueMessages(
                    new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });
                break;
        }

        await SendAndDrainAsync(topic);

        var messages = MessagesFor(topic.TopicId);
        switch (shape)
        {
            case TurnShape.MultiTurnContent:
                messages.Count.ShouldBe(2);
                messages[0].Content.ShouldBe("First turn");
                messages[1].Content.ShouldBe("Second turn");
                break;
            case TurnShape.ReasoningOnlyThenContent:
                messages.Count.ShouldBe(2);
                messages[0].Reasoning.ShouldBe("Thinking step");
                messages[0].Content.ShouldBeEmpty();
                messages[1].Content.ShouldBe("Final answer");
                break;
            case TurnShape.ToolCallsOnlyThenContent:
                messages.Count.ShouldBe(2);
                messages[0].Tools!.Single().CallId.ShouldBe("search");
                messages[0].Content.ShouldBeEmpty();
                messages[1].Content.ShouldBe("Found results");
                break;
            case TurnShape.EmptyOnly:
                messages.ShouldBeEmpty();
                break;
        }
    }

    [Theory]
    [InlineData(ExceptionKind.OperationCanceled, false, null)]
    [InlineData(ExceptionKind.InvalidOperation, true, "Something went wrong")]
    [InlineData(ExceptionKind.ContainsOperationCanceledText, true, null)]
    public async Task SendMessageAsync_WithException_ClassifiesError(
        ExceptionKind kind, bool expectErrorMessage, string? expectedContent)
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.SetExceptionToThrow(ExceptionFor(kind));

        await SendAndDrainAsync(topic);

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
    [InlineData(ErrorChunkKind.OperationCanceledText, false, false, null)]
    [InlineData(ErrorChunkKind.NonTransient, true, true, "Connection reset by peer")]
    public async Task SendMessageAsync_WithErrorChunk_ClassifiesErrorAndToast(
        ErrorChunkKind kind, bool expectErrorMessage, bool expectToast, string? expectedContent)
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.EnqueueError(ErrorTextFor(kind));

        await SendAndDrainAsync(topic);

        var messages = MessagesFor(topic.TopicId);
        if (expectErrorMessage)
        {
            messages.ShouldContain(m => m.IsError && m.Content == expectedContent);
        }
        else
        {
            messages.ShouldNotContain(m => m.IsError);
        }

        if (expectToast)
        {
            _toastStore.State.Toasts.Count.ShouldBe(1);
            _toastStore.State.Toasts[0].Message.ShouldBe(expectedContent);
        }
        else
        {
            _toastStore.State.Toasts.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task SendMessageAsync_MessageIdCommittedByAnEarlierStream_UpdatesTheExistingMessage()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "first", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });
        await SendAndDrainAsync(topic);

        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "first and more", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });
        await SendAndDrainAsync(topic);

        var messages = MessagesFor(topic.TopicId);
        messages.Count.ShouldBe(1);
        messages[0].Content.ShouldBe("first and more");
    }

    [Fact]
    public async Task SendMessageAsync_MessageIdPresentFromHistory_UpdatesTheExistingMessage()
    {
        var topic = CreateTopic();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, [
            new ChatMessageModel { Role = "assistant", Content = "partial", MessageId = "msg-1" }
        ]));
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = "partial and the rest", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });

        await SendAndDrainAsync(topic);

        var messages = MessagesFor(topic.TopicId);
        messages.Count.ShouldBe(1);
        messages[0].Content.ShouldBe("partial and the rest");
    }
}