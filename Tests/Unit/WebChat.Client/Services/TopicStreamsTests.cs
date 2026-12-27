using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;

namespace Tests.Unit.WebChat.Client.Services;

public sealed class TopicStreamsTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly MessagesStore _messagesStore;
    private readonly StreamingStore _streamingStore;
    private readonly TopicStreams _streams;
    private readonly TaskCompletionSource _running = new();

    public TopicStreamsTests()
    {
        _messagesStore = new MessagesStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);
        _streams = new TopicStreams(_dispatcher, _messagesStore);
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
    }

    public void Dispose()
    {
        _running.TrySetResult();
        _messagesStore.Dispose();
        _streamingStore.Dispose();
    }

    // A reply just started, shown and read.
    private StreamLease Open(string topicId = "topic-1")
    {
        var lease = _streams.TryBeginResume(topicId)!;
        _streams.TryShowResumed(lease, Resumed() with { TopicId = topicId });
        _streams.Read(lease, _ => _running.Task);
        return lease;
    }

    private static ReplyResumed Resumed(params ChatStreamMessage[] buffer) =>
        new("topic-1", new StreamState(true, buffer, buffer.LastOrDefault()?.MessageId ?? "", null, null));

    private static ReplyResumed OnStream(long number) =>
        new("topic-1", new StreamState(true, [], "", null, null, number));

    private static ChatStreamMessage Chunk(string content, string? messageId = "msg-1") =>
        new() { Content = content, MessageId = messageId };

    private IReadOnlyList<ChatMessageModel> Messages(string topicId = "topic-1") =>
        _messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId) ?? [];

    private StreamingContent? Buffer(string topicId = "topic-1") =>
        _streamingStore.State.StreamingByTopic.GetValueOrDefault(topicId);

    #region One reply at a time

    [Fact]
    public void TwoTopics_EachGetsItsOwnStream()
    {
        _dispatcher.Dispatch(new MessagesLoaded("topic-2", []));

        Open().Append(Chunk("one"));
        Open("topic-2").Append(Chunk("two"));

        Buffer()!.Content.ShouldBe("one");
        Buffer("topic-2")!.Content.ShouldBe("two");
    }

    #endregion

    #region A lease that still holds its topic

    [Fact]
    public void Append_TheLeaseHoldsTheTopic_AccumulatesInTheLiveBuffer()
    {
        var lease = Open();

        lease.Append(Chunk("Hello"));
        lease.Append(Chunk(" world"));

        Buffer()!.Content.ShouldBe("Hello world");
        Messages().ShouldBeEmpty();
    }

    [Fact]
    public void Append_AChunkThatAddsNothing_DrawsNothing()
    {
        var lease = Open();
        var seen = new List<IAction>();
        _dispatcher.RegisterCatchAll(seen.Add);

        lease.Append(new ChatStreamMessage { MessageId = "msg-1", IsComplete = true });

        seen.ShouldHaveSingleItem().ShouldBe(new TurnEnded("topic-1", AgentInitiated: false));
    }

    [Fact]
    public void Append_ToAMessageThePageShows_IsDrawnThereWithoutTouchingTheBuffer()
    {
        _dispatcher.Dispatch(new MessagesLoaded("topic-1",
            [new ChatMessageModel { Role = "assistant", Content = "out ", MessageId = "msg-1" }]));
        var lease = Open();

        lease.Append(Chunk("of sight"));

        Messages().Single().Content.ShouldBe("out of sight");
        Buffer()!.HasContent.ShouldBeFalse();
    }

    [Fact]
    public void Append_AnotherMessageBegins_KeepsTheOldOneOnThePageAndResetsTheBuffer()
    {
        var lease = Open();
        lease.Append(Chunk("first turn"));

        lease.Append(new ChatStreamMessage { MessageId = "msg-2", IsComplete = true });

        Messages().Count.ShouldBe(1);
        Messages()[0].Content.ShouldBe("first turn");
        Buffer()!.HasContent.ShouldBeFalse();
        _streams.Snapshot("topic-1").CurrentMessageId.ShouldBe("msg-2");
    }

    [Fact]
    public void Append_AMessageThisStreamWroteBefore_ContinuesIt()
    {
        var lease = Open();
        lease.Append(Chunk("first part ", "msg-1"));
        lease.Append(Chunk("other message", "msg-2"));

        lease.Append(Chunk("second part", "msg-1"));

        Messages().Select(m => m.Content).ShouldBe(["first part second part", "other message"]);
    }

    [Fact]
    public void Complete_TheLeaseHoldsTheTopic_CommitsTheTextAndEndsTheStream()
    {
        var lease = Open();
        lease.Append(Chunk("the whole answer"));

        lease.Complete();

        Messages().Single().Content.ShouldBe("the whole answer");
        _streams.Snapshot("topic-1").HasStream.ShouldBeFalse();
        _streamingStore.State.StreamingTopics.ShouldNotContain("topic-1");
    }

    [Fact]
    public async Task Complete_TheLeaseHoldsTheTopic_FinishesTheLeasesCompletion()
    {
        var lease = Open();

        lease.Complete();

        await lease.Completion;
    }

    // A tool call arrives on the topic's stream like everything else in the reply, and the message
    // it names is the message it belongs to — the same statement the rest of the stream makes.
    [Fact]
    public void Append_AToolCallForAMessageOfItsOwn_ShowsItInThatMessage()
    {
        var lease = Open();
        lease.Append(Chunk("writing", "msg-1"));

        lease.Append(new ChatStreamMessage { Tools = [TestTools.Call("search")], MessageId = "msg-2" });
        lease.Complete();

        Messages().Count.ShouldBe(2);
        Messages()[0].Content.ShouldBe("writing");
        Messages()[0].Tools.ShouldBeNull();
        Messages()[1].Tools!.Single().CallId.ShouldBe("search");
    }

    #endregion

    #region A lease that no longer holds its topic

    [Fact]
    public void Append_AStaleLease_DoesNothing()
    {
        var stale = Open();
        stale.Complete();
        var current = Open();
        current.Append(Chunk("the newer reply"));

        stale.Append(Chunk("from the old stream"));

        Buffer()!.Content.ShouldBe("the newer reply");
    }

    [Fact]
    public void Append_AStaleLeaseBeginningAnotherMessage_DoesNothing()
    {
        var stale = Open();
        stale.Complete();
        var current = Open();
        current.Append(Chunk("the newer reply"));

        stale.Append(Chunk("from the old stream", "msg-9"));

        Messages().ShouldBeEmpty();
        Buffer()!.Content.ShouldBe("the newer reply");
        _streams.Snapshot("topic-1").CurrentMessageId.ShouldBe("msg-1");
    }

    // The late-cleanup bug the forget-by-value rule used to catch: a stream ends after the user
    // has sent again, and its ending must not clear the state of the stream that replaced it.
    [Fact]
    public void Complete_AStaleLease_LeavesTheStreamThatHoldsTheTopicAlone()
    {
        var stale = Open();
        stale.Complete();
        var current = Open();
        current.Append(Chunk("the newer reply"));

        stale.Complete();

        _streams.Snapshot("topic-1").IsStreaming.ShouldBeTrue();
        _streamingStore.State.StreamingTopics.ShouldContain("topic-1");
        Buffer()!.Content.ShouldBe("the newer reply");
    }

    [Fact]
    public async Task Completion_TheTopicKeyedEndRanInstead_StillFinishes()
    {
        var lease = Open();

        _streams.End("topic-1");

        await lease.Completion;
    }

    #endregion

    #region Verbs keyed by topic, for callers holding no lease

    [Fact]
    public void FinalizeCurrent_ATopicThatIsStreaming_CommitsTheTextAndClearsTheBuffer()
    {
        var lease = Open();
        lease.Append(Chunk("half an answer"));

        _streams.FinalizeCurrent("topic-1");

        Messages().Single().Content.ShouldBe("half an answer");
        Buffer()!.HasContent.ShouldBeFalse();
        _streams.Snapshot("topic-1").IsStreaming.ShouldBeTrue();
    }

    // The stop button: what already arrived is kept, and the topic stops being busy.
    [Fact]
    public void End_ATopicThatIsStreaming_CommitsWhatArrivedAndEndsTheStream()
    {
        var lease = Open();
        lease.Append(Chunk("as far as it got"));

        _streams.End("topic-1");

        Messages().Single().Content.ShouldBe("as far as it got");
        _streams.Snapshot("topic-1").HasStream.ShouldBeFalse();
        _streamingStore.State.StreamingTopics.ShouldNotContain("topic-1");

        lease.Append(Chunk(" and more"));
        Messages().Single().Content.ShouldBe("as far as it got");
        Buffer().ShouldBeNull();
    }

    #endregion

    #region Resuming

    [Fact]
    public void TryBeginResume_ATopicWithNoStream_HandsBackALeaseAndMarksItResuming()
    {
        var lease = _streams.TryBeginResume("topic-1");

        lease.ShouldNotBeNull();
        _streams.Snapshot("topic-1").IsResuming.ShouldBeTrue();
        _streams.Snapshot("topic-1").IsStreaming.ShouldBeFalse();
    }

    [Fact]
    public void TryBeginResume_ATopicAlreadyResuming_Refuses()
    {
        _streams.TryBeginResume("topic-1");

        _streams.TryBeginResume("topic-1").ShouldBeNull();
    }

    [Fact]
    public void TryBeginResume_ATopicAlreadyStreaming_Refuses_AndLeavesItsLeaseWorking()
    {
        var first = Open();

        _streams.TryBeginResume("topic-1").ShouldBeNull();

        first.Append(Chunk("still mine"));
        Buffer()!.Content.ShouldBe("still mine");
    }

    [Fact]
    public void TryShowResumed_AResumingLease_UpgradesTheSameRecordInPlace()
    {
        var lease = _streams.TryBeginResume("topic-1")!;

        var upgraded = _streams.TryShowResumed(lease, Resumed(Chunk("already written")));

        upgraded.ShouldBeTrue();
        _streams.Snapshot("topic-1").IsStreaming.ShouldBeTrue();
        lease.Append(Chunk(" and the rest", "msg-1"));
        Buffer()!.Content.ShouldBe("already written and the rest");
    }

    // Showing comes before the wire is open, so the topic is streaming with nothing reading it
    // yet. That window is the reply's own: what it wrote is on screen and no second stream can
    // claim the topic.
    [Fact]
    public void TryShowResumed_BeforeTheWireIsRead_HoldsTheTopicAndShowsTheReply()
    {
        var lease = _streams.TryBeginResume("topic-1")!;

        _streams.TryShowResumed(lease, Resumed(Chunk("already written")));

        _streams.TryBeginFollowing("topic-1", started: 2).ShouldBeNull();
        _streamingStore.State.StreamingByTopic["topic-1"].Content.ShouldBe("already written");
        _streamingStore.State.StreamingByTopic["topic-1"].CurrentMessageId.ShouldBe("msg-1");
    }

    [Fact]
    public void TryShowResumed_AReplyBetweenTwoMessages_ShowsWhatItWroteAndNothingLive()
    {
        var lease = _streams.TryBeginResume("topic-1")!;

        _streams.TryShowResumed(lease, Resumed(
            new ChatStreamMessage { Content = "Q1", UserMessage = new UserMessageInfo("ana", null) }));

        Messages().ShouldHaveSingleItem().Content.ShouldBe("Q1");
        Buffer()!.HasContent.ShouldBeFalse();
    }

    [Fact]
    public void TryShowResumed_AStaleLease_Refuses()
    {
        var stale = _streams.TryBeginResume("topic-1")!;
        stale.Complete();
        Open();

        _streams.TryShowResumed(stale, Resumed()).ShouldBeFalse();
    }

    [Fact]
    public void Complete_AResumeThatFoundNothing_LeavesTheTopicIdle()
    {
        var lease = _streams.TryBeginResume("topic-1")!;

        lease.Complete();

        _streams.Snapshot("topic-1").HasStream.ShouldBeFalse();
        _streamingStore.State.StreamingTopics.ShouldNotContain("topic-1");
    }

    #endregion

    #region Told of a start

    // What it has written takes round trips to ask after, and it can be stopped meanwhile.
    [Fact]
    public void TryBeginFollowing_ShowsTheReplyAsRunningAtOnce()
    {
        _streams.TryBeginFollowing("topic-1", started: 1).ShouldNotBeNull();

        _streams.Snapshot("topic-1").IsShown.ShouldBeTrue();
        _streamingStore.State.StreamingTopics.ShouldContain("topic-1");
    }

    [Fact]
    public void TryBeginResume_ShowsNothingUntilAReplyIsFound()
    {
        _streams.TryBeginResume("topic-1");

        _streams.Snapshot("topic-1").IsShown.ShouldBeFalse();
        _streamingStore.State.StreamingTopics.ShouldNotContain("topic-1");
    }

    // A resume may hold the hub's answer from before the reply began.
    [Theory]
    [InlineData(5L)]
    [InlineData(null)]
    public void ToldOfAStart_WhileAResumeAsks_IsItsToAskAfterAgain_WhenItFindsNothing(long? started)
    {
        var resume = _streams.TryBeginResume("topic-1")!;

        _streams.ToldOfAStart("topic-1", started).ShouldBeTrue();

        _streamingStore.State.StreamingTopics.ShouldContain("topic-1");
        resume.Complete().ShouldBeTrue();
        _streams.TryBeginFollowing("topic-1", started: null)!.Complete().ShouldBeFalse();
    }

    [Theory]
    [InlineData(5L, false)]
    [InlineData(null, false)]
    [InlineData(6L, true)]
    public void ToldOfAStart_WhileAResumeAsks_IsAskedAfterAgainOnlyIfTheReplyFoundIsAnother(long? started, bool another)
    {
        var resume = _streams.TryBeginResume("topic-1")!;
        _streams.ToldOfAStart("topic-1", started);
        _streams.TryShowResumed(resume, OnStream(5));

        resume.Complete().ShouldBe(another);
    }

    [Theory]
    [InlineData(5L, false)]
    [InlineData(6L, true)]
    public void ToldOfAStart_WhileAReplyIsRead_IsAskedAfterOnceItEnds_UnlessItIsThatReply(long started, bool another)
    {
        var reading = _streams.TryBeginResume("topic-1")!;
        _streams.TryShowResumed(reading, OnStream(5));

        _streams.ToldOfAStart("topic-1", started).ShouldBeTrue();

        reading.Complete().ShouldBe(another);
    }

    // The stop ends what the page read; the reply told of since is another's, and still to be followed.
    [Fact]
    public void ToldOfAStart_ThenStopped_IsStillAskedAfterByTheReaderThatWasStopped()
    {
        var reading = _streams.TryBeginResume("topic-1")!;
        _streams.TryShowResumed(reading, OnStream(5));
        _streams.ToldOfAStart("topic-1", 6);

        _streams.End("topic-1");

        reading.Complete().ShouldBeTrue();
    }

    [Fact]
    public void ToldOfAStart_ThisPageHasFollowedToItsEnd_IsSeenTo()
    {
        var reading = _streams.TryBeginFollowing("topic-1", 5)!;
        reading.Complete();

        _streams.ToldOfAStart("topic-1", 5).ShouldBeTrue();
        _streams.ToldOfAStart("topic-1", 6).ShouldBeFalse();
    }

    // Nobody reads it, so the word of a start is as good a moment as any to ask.
    [Fact]
    public void ToldOfAStart_OfAReplyWaitingForItsWire_IsTheCallersToFollow()
    {
        var topic = new StoredTopic { TopicId = "topic-1", AgentId = "agent-1", Name = "Topic" };
        _streams.TryBeginFollowing("topic-1", 5)!.LoseWire(topic);

        _streams.ToldOfAStart("topic-1", 5).ShouldBeFalse();
    }

    #endregion

    #region The record

    [Fact]
    public void Snapshot_AStreamingTopic_CarriesTheTaskTheMessageAndTheMessageId()
    {
        var lease = Open();
        lease.Append(Chunk("partway", "msg-1"));

        var snapshot = _streams.Snapshot("topic-1");

        snapshot.Phase.ShouldBe(TopicStreamPhase.Streaming);
        snapshot.Stream.ShouldBe(_running.Task);
        snapshot.Message!.Content.ShouldBe("partway");
        snapshot.CurrentMessageId.ShouldBe("msg-1");
    }

    // The projection follows the record: one started, one chunk carrying the whole accumulated
    // message, one completion.
    [Fact]
    public void AStreamFromStartToEnd_PublishesTheProjectionForRendering()
    {
        var seen = new List<IAction>();
        _dispatcher.RegisterCatchAll(seen.Add);

        var lease = Open();
        lease.Append(Chunk("Hi"));
        lease.Append(Chunk(" there"));
        lease.Complete();

        seen.OfType<StreamStarted>().Count().ShouldBe(1);
        seen.OfType<StreamChunk>().Select(c => c.Content).ShouldBe(["Hi", "Hi there"]);
        seen.OfType<StreamCompleted>().Count().ShouldBe(1);
    }

    #endregion

    #region Whose turn it is on

    // A turn's end is told once the page has all of its reply, and as whose it is: a service's runs beside a person's.
    [Fact]
    public void Append_ATurnsEnd_IsToldAfterItsReply_AsAPersonsOrAServices()
    {
        var told = Told();
        var lease = Open();

        lease.Append(Chunk("one, "));
        lease.Append(Chunk("water the plants", "fire-1") with { AgentInitiated = true });
        lease.Append(new ChatStreamMessage { MessageId = "topic-1", IsComplete = true, AgentInitiated = true });
        lease.Append(Chunk("two"));
        lease.Append(new ChatStreamMessage { MessageId = "topic-1", IsComplete = true });

        told.ShouldBe(["one, ", "service: water the plants", "service's end", "one, two", "end"]);
        Messages().Select(m => m.Content).ShouldBe(["one, two", "water the plants"]);
    }

    [Fact]
    public void AStaleLease_TellsNoTurn()
    {
        var lease = Open();
        _streams.End("topic-1");
        var told = Told();

        lease.Asked(Sent("first", "c-1").ToChatMessageModel());
        lease.Append(new ChatStreamMessage { MessageId = "topic-1", IsComplete = true });

        told.ShouldBeEmpty();
    }

    // The hub writes on the wire only what came after the state, so the ends in it are told nowhere else.
    [Fact]
    public void TryShowResumed_TellsTheTurnsItsStateHolds_InTheStreamsOrder()
    {
        var told = Told();

        _streams.TryShowResumed(_streams.TryBeginResume("topic-1")!, Resumed(
            Sent("first", "c-1") with { SequenceNumber = 1 },
            Chunk("one, two", "msg-1") with { SequenceNumber = 6 },
            Sent("water the plants", null) with { SequenceNumber = 3 },
            Chunk("the plants", "fire-1") with { SequenceNumber = 4, AgentInitiated = true },
            new ChatStreamMessage { MessageId = "topic-1", IsComplete = true, AgentInitiated = true, SequenceNumber = 5 },
            new ChatStreamMessage { MessageId = "topic-1", IsComplete = true, SequenceNumber = 7 },
            Sent("second", "c-2") with { SequenceNumber = 8 },
            new ChatStreamMessage { Error = "The model failed.", IsComplete = true, SequenceNumber = 9 },
            Chunk("three", "msg-2") with { SequenceNumber = 10 }));

        told.ShouldBe([
            "asked: first", "announced: water the plants", "service: the plants", "service's end", "one, two", "end",
            "asked: second", "three"
        ]);
    }

    private static ChatStreamMessage Sent(string words, string? sentAs) => new()
    {
        Content = words, UserMessage = new UserMessageInfo("fran", DateTimeOffset.UnixEpoch, "Fran", sentAs)
    };

    // What whoever follows the topic's replies is told, as it is told.
    private List<string> Told()
    {
        var told = new List<string>();
        _dispatcher.RegisterHandler<TurnAsked>(a => told.Add($"{(a.IsSentHere ? "asked" : "announced")}: {a.Message.Content}"));
        _dispatcher.RegisterHandler<ReplyGrew>(a => told.Add((a.AgentInitiated ? "service: " : "") + a.Message.Content));
        _dispatcher.RegisterHandler<TurnEnded>(a => told.Add(a.AgentInitiated ? "service's end" : "end"));
        return told;
    }

    #endregion
}