using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

// One reply in flight per topic, asserted over the whole client with only the transport
// scripted. These are the invariants the module exists for, so they belong at the seam where
// a future caller could break them without touching the module.
public sealed class TopicStreamFlowTests
{
    [Fact]
    public async Task ASend_ToAnIdleTopic_OpensOneReply()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var reply = new GatedChatStream();
        transport.StartsSends(reply);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));
        transport.Sends.Count.ShouldBe(1);
        reply.Release();
    }

    // The late-cleanup case: the first reply's loop only finishes after the user has sent
    // again, and by then a newer stream holds the topic. Its ending must change nothing.
    [Fact]
    public async Task AnOldReplysEnding_AfterTheUserSentAgain_LeavesTheNewOneAlone()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var older = new GatedChatStream();
        var newer = new GatedChatStream();
        transport.StartsSends(older, newer);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));
        var olderReply = client.Service<TopicStreams>().Snapshot("topic-1");

        client.Dispatcher.Dispatch(new CancelStreaming("topic-1"));
        await olderReply.Completion!;
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "second"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));
        older.Release();
        await olderReply.Stream!;

        client.Service<TopicStreams>().Snapshot("topic-1").IsStreaming.ShouldBeTrue();
        client.Streaming.State.StreamingTopics.ShouldContain("topic-1");
        newer.Release();
    }

    [Fact]
    public async Task TheStopButton_KeepsTheTextThatHadAlreadyArrived()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() =>
            client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");

        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;
        client.Dispatcher.Dispatch(new CancelStreaming("topic-1"));

        await replyEnding;
        AssistantMessages(client).ShouldContain(message => message.Content == "thinking");
        reply.Release();
    }

    [Fact]
    public async Task ADeleteMidReply_EndsTheReplyAndKeepsNothingStreaming()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));

        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;
        client.Dispatcher.Dispatch(new RemoveTopic("topic-1", "agent-1", 10, 20));

        await replyEnding;
        transport.Calls.ShouldContain(call => call.MethodName == "CancelTopic");
        client.Service<TopicStreams>().Snapshot("topic-1").HasStream.ShouldBeFalse();
        reply.Release();
    }

    // A resolved approval takes the prompt off screen and says nothing about the reply. What it
    // let through arrives on the topic's stream, so this push must leave an idle conversation
    // idle rather than sprout a streaming bubble out of it.
    [Fact]
    public async Task AResolvedApproval_ForAnIdleTopic_LeavesNothingBehind()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);

        transport.Raise("OnApprovalResolved", new ApprovalResolvedNotification("topic-1", "approval-1"));

        await Task.Delay(20);
        client.Streaming.State.StreamingByTopic.ShouldNotContainKey("topic-1");
        client.Streaming.State.StreamingTopics.ShouldNotContain("topic-1");
    }

    // Another person writing into the conversation closes off what the agent had written so
    // far, so the two do not merge into one bubble.
    [Fact]
    public async Task AnotherPersonsMessage_ArrivingMidReply_ClosesOffWhatTheAgentHadWritten()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() =>
            client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");

        reply.Write(new ChatStreamMessage
        {
            Content = "and one more thing", UserMessage = new UserMessageInfo("someone-else", DateTimeOffset.UnixEpoch)
        });

        await TestChat.Eventually(() => AssistantMessages(client).Any(m => m.Content == "thinking"));
        client.Streaming.State.StreamingByTopic["topic-1"].HasContent.ShouldBeFalse();
        reply.Release();
    }

    // Closing off the half-written bubble does not end the message: the reply carries on under
    // the same id, and what arrives after has to extend the bubble rather than replace it.
    [Fact]
    public async Task AnotherPersonsMessage_MidReply_LeavesTheRestOfTheReplyExtendingTheBubble()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() =>
            client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");
        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;

        reply.Write(new ChatStreamMessage
        {
            Content = "and one more thing", UserMessage = new UserMessageInfo("someone-else", DateTimeOffset.UnixEpoch)
        });
        await TestChat.Eventually(() => AssistantMessages(client).Any(m => m.Content == "thinking"));
        reply.Write(new ChatStreamMessage { Content = " and the rest", MessageId = "m-1" });
        reply.Release();

        await replyEnding;
        AssistantMessages(client).ShouldHaveSingleItem().Content.ShouldBe("thinking and the rest");
    }

    // The same where the agent says something else first, and only then comes back to that message.
    [Fact]
    public async Task AnotherPersonsMessage_MidReply_IsNoReasonToSayTheFirstHalfTwice()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => client.Service<TopicStreams>().Snapshot("topic-1").HasStream);
        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;

        reply.Write(new ChatStreamMessage { Content = " hard", MessageId = "m-1" });
        reply.Write(new ChatStreamMessage
        {
            Content = "and one more thing", UserMessage = new UserMessageInfo("someone-else", DateTimeOffset.UnixEpoch)
        });
        reply.Write(new ChatStreamMessage { Content = "of that too", MessageId = "m-2" });
        reply.Write(new ChatStreamMessage { Content = " and the rest", MessageId = "m-1" });
        reply.Release();

        await replyEnding;
        AssistantMessages(client).Select(m => m.Content).ShouldBe(["thinking hard and the rest", "of that too"]);
    }

    // The page draws a message once, and hears of its turn whenever the stream says it: its own send is on the page
    // before the stream has it. An error is no turn's end, which follows it.
    [Fact]
    public async Task TheTurnsOnTheWire_AreTold_WhetherThePageShowsTheirMessagesOrNot()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var told = new List<string>();
        var reply = new GatedChatStream { Opening = null };
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => client.Service<TopicStreams>().Snapshot("topic-1").IsStreaming);
        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;
        client.Service<Dispatcher>().RegisterHandler<TurnAsked>(asked => told.Add($"asked: {asked.Message.Content}"));
        client.Service<Dispatcher>().RegisterHandler<TurnEnded>(_ => told.Add("end"));

        reply.Write(HubSends.MessageOf(transport.Sends.Single()));
        reply.Write(new ChatStreamMessage { Error = "The model refused.", IsComplete = true });
        reply.Write(new ChatStreamMessage { IsComplete = true, MessageId = "topic-1" });
        reply.Write(new ChatStreamMessage
        {
            Content = "and me?", UserMessage = new UserMessageInfo("someone-else", DateTimeOffset.UnixEpoch, "Ana", "c-ana")
        });
        reply.Release();

        await replyEnding;
        told.ShouldBe(["asked: hello", "end", "asked: and me?"]);
        client.Messages.State.MessagesByTopic["topic-1"].Where(m => m.Role == "user").Select(m => m.Content)
            .ShouldBe(["hello", "and me?"]);
    }

    // A flaky network can push the same start twice. The topic is claimed before the resume
    // asks the server anything, so the second push finds it taken and the reply is not doubled.
    [Fact]
    public async Task TwoPushedStreamStarts_BackToBack_ResumeTheReplyOnce()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var resumed = new GatedChatStream();
        transport.Answer("GetStreamState", new StreamState(
            true, [new ChatStreamMessage { Content = "half written", MessageId = "m-1" }], "m-1", null, null));
        transport.Answer("ResumeStreamFrom", _ => resumed.Chunks());

        transport.Raise("OnStreamStarted", new StreamStartedNotification("topic-1"));
        transport.Raise("OnStreamStarted", new StreamStartedNotification("topic-1"));

        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));
        transport.Calls.Count(call => call.MethodName == "ResumeStreamFrom").ShouldBe(1);
        resumed.Release();
    }

    // A page asks whether a reply is in flight as it opens a topic, and holds the topic while it asks.
    // A reply that starts between the hub's answer (nothing) and the end of that asking is pushed to a
    // page that would not ask again: beside a second suite, a member who opened a shared topic as its
    // owner sent never saw the reply written.
    [Fact]
    public async Task APushedStreamStart_WhileAnEarlierAskHeardOfNothing_StillFollowsTheReply()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var resumed = new GatedChatStream();
        transport.Answer("ResumeStreamFrom", _ => resumed.Chunks());
        var started = false;
        transport.Answer("GetPendingQuestionsForTopic", _ =>
        {
            if (!started)
            {
                // The reply starts here: after this ask's stream state was answered, before it lets go.
                started = true;
                transport.Answer("GetStreamState", new StreamState(
                    true, [new ChatStreamMessage { Content = "half written", MessageId = "m-1" }], "m-1", null, null));
                transport.Raise("OnStreamStarted", new StreamStartedNotification("topic-1"));
            }

            return (IReadOnlyList<QuestionAskedMessage>)[];
        });

        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));

        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));
        transport.Calls.Count(call => call.MethodName == "ResumeStreamFrom").ShouldBe(1);
        resumed.Release();
    }

    // Between chunks the reply says nothing — a tool call can hold it for minutes — so attaching
    // to the stream is a wait with no end in sight. What the reply has written so far came back
    // from GetStreamState before that wait began, and it belongs on screen then, not whenever
    // the agent next speaks.
    [Fact]
    public async Task AResume_WhileTheReplyIsBetweenChunks_ShowsWhatItHasWrittenWithoutWaiting()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var resumed = new GatedChatStream { Opening = null };
        transport.Answer("GetStreamState", new StreamState(
            true, [new ChatStreamMessage { Content = "half written", MessageId = "m-1" }], "m-1", "hello", null));
        transport.Answer("ResumeStreamFrom", _ => resumed.Chunks());

        transport.Raise("OnStreamStarted", new StreamStartedNotification("topic-1"));

        await TestChat.Eventually(() =>
            client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "half written");
        client.Messages.State.MessagesByTopic["topic-1"]
            .ShouldContain(message => message.Role == "user" && message.Content == "hello");
        resumed.Release();
    }

    [Fact]
    public async Task APushedStreamStart_WhenTheServerHasNothingInProgress_LeavesTheTopicIdle()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);

        transport.Raise("OnStreamStarted", new StreamStartedNotification("topic-1"));

        await TestChat.Eventually(() => transport.Calls.Any(call => call.MethodName == "GetStreamState"));
        client.Streaming.State.StreamingTopics.ShouldNotContain("topic-1");
        client.Service<TopicStreams>().Snapshot("topic-1").HasStream.ShouldBeFalse();
    }

    // An approved tool call comes down the topic's stream labelled with the message it belongs to,
    // and the approval's own push says only that the prompt is gone. The reply that follows keeps
    // writing the same message, so the call and the answer stay in one bubble.
    [Fact]
    public async Task AnApprovedToolCall_ArrivingOnTheStream_KeepsTheReplyInOneMessage()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var reply = new GatedChatStream
        {
            Opening = new ChatStreamMessage
            {
                ApprovalRequest = new ToolApprovalRequestMessage(
                    "approval-1", [new ToolApprovalRequest("m-1", "glob", new Dictionary<string, object?>())])
            }
        };
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));

        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;
        transport.Raise("OnApprovalResolved", new ApprovalResolvedNotification("topic-1", "approval-1"));
        reply.Write(new ChatStreamMessage { Tools = TestTools.Calls("glob"), MessageId = "m-1" });
        reply.Write(new ChatStreamMessage { Content = "Done", MessageId = "m-1" });
        reply.Release();

        await replyEnding;
        var message = AssistantMessages(client).ShouldHaveSingleItem();
        message.Content.ShouldBe("Done");
        message.Tools!.Single().CallId.ShouldBe("glob");
    }

    private static IReadOnlyList<ChatMessageModel> AssistantMessages(ScriptedChatClient client) =>
        client.Messages.State.MessagesByTopic
            .GetValueOrDefault("topic-1", [])
            .Where(message => message.Role == "assistant")
            .ToList();

    private static void SeedTopic(ScriptedChatClient client)
    {
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([StoredTopic.FromMetadata(TestChat.Topic("topic-1"))]));
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
    }
}