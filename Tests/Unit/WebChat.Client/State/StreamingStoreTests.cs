using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Streaming;

namespace Tests.Unit.WebChat.Client.State;

public class StreamingStoreTests : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly StreamingStore _store;

    public StreamingStoreTests()
    {
        _dispatcher = new Dispatcher();
        _store = new StreamingStore(_dispatcher);
    }

    public void Dispose() => _store.Dispose();

    [Fact]
    public void StreamChunk_ReplacesAllContentTypes()
    {
        // The service accumulates and sends full values in each chunk
        _dispatcher.Dispatch(new StreamStarted("topic-1"));
        _dispatcher.Dispatch(new StreamChunk("topic-1", "Hello", "Thinking ", TestTools.Calls("tool1"), "msg-1"));
        _dispatcher.Dispatch(new StreamChunk("topic-1", "Hello World", "Thinking about this", TestTools.Calls("tool1", "tool2"), "msg-1"));

        var content = _store.State.StreamingByTopic["topic-1"];
        content.Content.ShouldBe("Hello World");
        content.Reasoning.ShouldBe("Thinking about this");
        content.Tools!.Select(t => t.CallId).ShouldBe(["tool1", "tool2"]);
    }

    [Fact]
    public void StreamChunk_UpdatesCurrentMessageId()
    {
        _dispatcher.Dispatch(new StreamStarted("topic-1"));
        _dispatcher.Dispatch(new StreamChunk("topic-1", "Hello", null, null, "msg-1"));

        _store.State.StreamingByTopic["topic-1"].CurrentMessageId.ShouldBe("msg-1");

        _dispatcher.Dispatch(new StreamChunk("topic-1", " World", null, null, "msg-2"));

        _store.State.StreamingByTopic["topic-1"].CurrentMessageId.ShouldBe("msg-2");
    }

    [Fact]
    public void StreamCompleted_ClearsStreamingState()
    {
        _dispatcher.Dispatch(new StreamStarted("topic-1"));
        _dispatcher.Dispatch(new StreamChunk("topic-1", "Hello", null, null, "msg-1"));
        _dispatcher.Dispatch(new StreamCompleted("topic-1"));

        _store.State.StreamingByTopic.ShouldNotContainKey("topic-1");
        _store.State.StreamingTopics.ShouldNotContain("topic-1");
    }

    [Fact]
    public void TheTurnsOnAStream_AreAPersonsOneAtATime_AndTheServicesBesideIt()
    {
        _dispatcher.Dispatch(new StreamStarted("topic-1"));
        turns().ShouldBe(new RunningTurns());

        // Two messages answered together are one turn.
        asked("c-1");
        asked("c-2");
        asked(null);
        turns().ShouldBe(new RunningTurns(Persons: true, Services: 1));

        _dispatcher.Dispatch(new TurnEnded("topic-1", AgentInitiated: false));
        turns().ShouldBe(new RunningTurns(Services: 1));
        turns().Any.ShouldBeTrue();

        // One that began with no message announced ends all the same.
        _dispatcher.Dispatch(new TurnEnded("topic-1", AgentInitiated: true));
        _dispatcher.Dispatch(new TurnEnded("topic-1", AgentInitiated: true));
        turns().Any.ShouldBeFalse();

        // Told from its start again when it is taken up after an interruption.
        asked("c-3");
        asked(null);
        _dispatcher.Dispatch(new StreamStarted("topic-1"));
        turns().ShouldBe(new RunningTurns());

        asked(null);
        _dispatcher.Dispatch(new StreamCompleted("topic-1"));
        _store.State.TurnsByTopic.ShouldNotContainKey("topic-1");

        void asked(string? sentAs) => _dispatcher.Dispatch(new TurnAsked(
            "topic-1", new ChatMessageModel { Role = "user", Content = "hello", CorrelationId = sentAs }));

        RunningTurns turns() => _store.State.TurnsByTopic["topic-1"];
    }

    // A chunk for a topic with no reply in flight used to be dropped here, because six writers
    // could emit one. TopicStreams is the only writer now and answers that itself, so the
    // guard is gone; TopicStreamFlowTests holds what a user would notice if it came back.

    [Fact]
    public void StreamChunk_HandlesNullMessageIdGracefully()
    {
        _dispatcher.Dispatch(new StreamStarted("topic-1"));
        _dispatcher.Dispatch(new StreamChunk("topic-1", "Hello", null, null, "msg-1"));
        _dispatcher.Dispatch(new StreamChunk("topic-1", " World", null, null, null));

        var content = _store.State.StreamingByTopic["topic-1"];
        content.CurrentMessageId.ShouldBe("msg-1"); // Preserved from previous
    }
}