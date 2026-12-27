using System.Net.WebSockets;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

// A reply whose wire was lost — a phone's socket, dead when its page comes back — is not over: the page
// keeps it in flight, says nothing, and whoever asks the server next (becoming live again, a push) either
// takes it up where it was or finds it ended. Over the whole client, with only the transport scripted.
public sealed class TopicStreamLostWireTests
{
    private static readonly WebSocketException _socketDied = new(WebSocketError.ConnectionClosedPrematurely);

    [Fact]
    public async Task AWireLostMidReply_KeepsTheReplyInFlight_AndSaysNothing()
    {
        await using var client = new ScriptedChatClient();
        var reply = await LoseTheWireMidReplyAsync(client);

        client.Streaming.State.StreamingTopics.ShouldContain("topic-1");
        client.Toasts.State.Toasts.ShouldBeEmpty();
        AssistantMessages(client).ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            message => message.Content.ShouldBe("thinking"),
            message => message.IsError.ShouldBeFalse());
        reply.Release();
    }

    [Fact]
    public async Task AWireLostMidReply_OnceLiveAgain_IsTakenUpAsTheSameReply_NeverSeenToEnd()
    {
        await using var client = new ScriptedChatClient();
        await LoseTheWireMidReplyAsync(client);
        var everEnded = false;
        using var watching = client.Streaming.StateObservable
            .Subscribe(state => everEnded |= !state.StreamingTopics.Contains("topic-1"));
        var resumed = new GatedChatStream { Opening = null };
        client.Transport.Answer("GetStreamState", new StreamState(
            true, [new ChatStreamMessage { Content = "thinking and", MessageId = "m-1" }], "m-1", "hello", null));
        client.Transport.Answer("ResumeStreamFrom", _ => resumed.Chunks());

        await client.Transport.RaiseReconnectedAsync("connection-2");

        await TestChat.Eventually(() => client.Transport.Calls.Any(call => call.MethodName == "ResumeStreamFrom"));
        resumed.Write(new ChatStreamMessage { Content = " the rest", MessageId = "m-1" });
        resumed.Write(new ChatStreamMessage { IsComplete = true, MessageId = "m-1" });
        everEnded.ShouldBeFalse();
        resumed.Release();

        await TestChat.Eventually(() => !client.Streaming.State.StreamingTopics.Contains("topic-1"));
        AssistantMessages(client).ShouldHaveSingleItem().Content.ShouldBe("thinking and the rest");
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // Nothing reports a finished reply as in flight, so every reply left waiting is asked about by name.
    [Fact]
    public async Task AWireLostMidReply_WhoseReplyEndedMeanwhile_EndsOnceLiveAgain_AndReadsWhatWasKept()
    {
        await using var client = new ScriptedChatClient();
        await LoseTheWireMidReplyAsync(client);
        var read = client.Transport.Calls.Count(call => call.MethodName == "GetHistoryOutline");
        client.Transport.RunsNothing();

        await client.Transport.RaiseReconnectedAsync("connection-2");
        await TestChat.Eventually(() => !client.Streaming.State.StreamingTopics.Contains("topic-1"));
        client.Service<TopicStreams>().Snapshot("topic-1").HasStream.ShouldBeFalse();
        await TestChat.Eventually(() => client.Transport.Calls.Count(call => call.MethodName == "GetHistoryOutline") > read);
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // The reply ended between the page's asking what was in flight and its reading the conversation and
    // opening the wire: the state said a call was out, the conversation did not hold the reply yet, and the
    // wire had nothing left to bring. The page asks the conversation again until the reply is kept, and
    // draws it under the call it holds (a cut connection approved at once, once under the full suite).
    [Fact]
    public async Task AWireLostMidReply_WhoseReplyEndsAsItIsTakenUp_IsReadOnceItIsKept()
    {
        await using var client = new ScriptedChatClient();
        var called = new ChatStreamMessage { MessageId = "m-1", Tools = TestTools.Calls("c1") };
        await LoseTheWireMidReplyAsync(client, called);
        var asked = new ChatHistoryMessage(null, "user", "hello", null, null, EntryId: "e1");
        var kept = new ChatHistoryMessage("m-2", "assistant", "Done", null, null, EntryId: "e2",
            Steps: [new TurnStep(Tool: TestTools.Calls("c1")[0].Merge(TestTools.Answer("c1")))]);
        var reads = 0;
        client.Transport.Answer("GetStreamState", new StreamState(true, [called], "m-1", "hello", null));
        client.Transport.Answer("GetHistoryOutline", _ =>
            (IReadOnlyList<ChatHistoryMessage>)(Interlocked.Increment(ref reads) == 1 ? [asked] : [asked, kept]));
        var nothingLeft = new GatedChatStream { Opening = null };
        nothingLeft.Release();
        client.Transport.Answer("ResumeStreamFrom", _ => nothingLeft.Chunks());

        await client.Transport.RaiseReconnectedAsync("connection-2");

        await TestChat.Eventually(() => AssistantMessages(client).Any(message => message.Content == "Done"));
        client.Streaming.State.StreamingTopics.ShouldNotContain("topic-1");
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // Live for a moment and gone again before the server answered: still waiting, and asked about again
    // the next time.
    [Fact]
    public async Task AWireLostMidReply_AskedAboutOverAWireThatDiesAgain_GoesOnWaiting()
    {
        await using var client = new ScriptedChatClient();
        await LoseTheWireMidReplyAsync(client);
        client.Transport.Answer("GetStreamState", _ => throw _socketDied);

        await client.Transport.RaiseReconnectedAsync("connection-2");

        await TestChat.Eventually(() => client.Transport.Calls.Any(call => call.MethodName == "GetStreamState"));
        await TestChat.Eventually(() => client.Service<TopicStreams>().Snapshot("topic-1").AwaitsItsWire);
        client.Streaming.State.StreamingTopics.ShouldContain("topic-1");

        client.Transport.Answer("GetStreamState", (object?)null);
        await client.Transport.RaiseReconnectedAsync("connection-3");

        await TestChat.Eventually(() => !client.Streaming.State.StreamingTopics.Contains("topic-1"));
    }

    [Fact]
    public async Task TheStopButton_OnAReplyWhoseWireWasLost_EndsIt()
    {
        await using var client = new ScriptedChatClient();
        await LoseTheWireMidReplyAsync(client);

        client.Dispatcher.Dispatch(new CancelStreaming("topic-1"));

        await TestChat.Eventually(() => !client.Streaming.State.StreamingTopics.Contains("topic-1"));
        client.Service<TopicStreams>().Snapshot("topic-1").HasStream.ShouldBeFalse();
        AssistantMessages(client).ShouldHaveSingleItem().Content.ShouldBe("thinking");
    }

    [Fact]
    public async Task ADelete_OfATopicWhoseReplysWireWasLost_EndsItAndKeepsNothingStreaming()
    {
        await using var client = new ScriptedChatClient();
        await LoseTheWireMidReplyAsync(client);

        client.Dispatcher.Dispatch(new RemoveTopic("topic-1", "agent-1", 10, 20));

        await TestChat.Eventually(() => !client.Streaming.State.StreamingTopics.Contains("topic-1"));
        client.Service<TopicStreams>().Snapshot("topic-1").HasStream.ShouldBeFalse();
        client.Service<TopicStreams>().AwaitingTheirWire.ShouldBeEmpty();
    }

    private static async Task<GatedChatStream> LoseTheWireMidReplyAsync(ScriptedChatClient client, ChatStreamMessage? opening = null)
    {
        var transport = await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([StoredTopic.FromMetadata(TestChat.Topic("topic-1"))]));
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
        var reply = opening is null ? new GatedChatStream() : new GatedChatStream { Opening = opening };
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1") is { } drawn
            && (opening is null ? drawn.Content == "thinking" : drawn.Tools is { Count: > 0 }));

        reply.Fault(_socketDied);

        await TestChat.Eventually(() => client.Service<TopicStreams>().Snapshot("topic-1").AwaitsItsWire);
        return reply;
    }

    private static IReadOnlyList<ChatMessageModel> AssistantMessages(ScriptedChatClient client) =>
        client.Messages.State.MessagesByTopic
            .GetValueOrDefault("topic-1", [])
            .Where(message => message.Role == "assistant")
            .ToList();
}