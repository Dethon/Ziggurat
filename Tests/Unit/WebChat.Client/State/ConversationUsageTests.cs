using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Usage;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.State;

// What a conversation has cost and what it reads as now is the hub's to say, counted by the agent as
// each request answers: a page asks as it opens the conversation, each time a round of the reply it is
// reading has answered (a call's answer arriving is the first it hears of one), as the reply ends, and
// as it comes back from an interruption on it.
public sealed class ConversationUsageTests
{
    private static readonly ConversationUsage _first = new(1_200, 80, 900, 1, 1_280, 500_000, 1_000_000);
    private static readonly ConversationUsage _second = new(2_700, 190, 2_100, 2, 1_610, 500_000, 1_000_000);

    [Fact]
    public async Task OpeningAConversation_ShowsWhatTheHubCounted_AskedByConversation()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("GetConversationUsage", _first);

        Seed(client, open: "topic-1");

        await TestChat.Eventually(() => Usage(client) == _first);
        var topic = client.Topics.State.Find("topic-1")!;
        transport.Calls.ShouldContain(call => call.MethodName == "GetConversationUsage"
            && call.Arguments.SequenceEqual(new object?[] { topic.AgentId, topic.ChatId, topic.ThreadId }));
    }

    [Fact]
    public async Task AConversationNothingWasAskedOf_ShowsNone()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();

        Seed(client, open: "topic-1");

        await TestChat.Eventually(() => transport.Calls.Any(call => call.MethodName == "GetConversationUsage"));
        await Eventually.Settle();
        Usage(client).ShouldBeNull();
    }

    [Fact]
    public async Task AReplyEnding_ShowsWhatItCost()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client, open: "topic-1");
        await TestChat.Eventually(() => transport.Calls.Any(call => call.MethodName == "GetConversationUsage"));
        var reply = new GatedChatStream();
        transport.Answer("SendMessage", _ => reply.Chunks());
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));
        transport.Answer("GetConversationUsage", _first);

        reply.Release();

        await TestChat.Eventually(() => Usage(client) == _first);
    }

    // A long turn's conversation grows with every round, and the round's cost is counted before its
    // calls run: the answer of one is when the page can first read it.
    [Fact]
    public async Task ACallAnsweringMidReply_ShowsWhatTheRoundCost_OncePerAnswer()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client, open: "topic-1");
        await TestChat.Eventually(() => Asked(transport) == 1);
        var reply = new GatedChatStream();
        transport.Answer("SendMessage", _ => reply.Chunks());
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "look around"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));

        reply.Write(new ChatStreamMessage { MessageId = "m-1", Tools = [new ToolCallStep { CallId = "c1", Name = "look", Arguments = "{}" }] });
        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic["topic-1"].Tools is { Count: 1 });
        await Eventually.Settle();
        Asked(transport).ShouldBe(1);

        transport.Answer("GetConversationUsage", _first);
        reply.Write(new ChatStreamMessage { MessageId = "m-1", Tools = [new ToolCallStep { CallId = "c1", Result = "seen", Outcome = ToolCallOutcome.Done }] });
        await TestChat.Eventually(() => Usage(client) == _first);

        // More of the same message says nothing new of what was counted.
        reply.Write(new ChatStreamMessage { MessageId = "m-1", Content = " and" });
        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic["topic-1"].Content.EndsWith(" and", StringComparison.Ordinal));
        await Eventually.Settle();
        Asked(transport).ShouldBe(2);
        reply.Release();
    }

    // A turn's answers all come under one message, between the model's own. By the second round that message
    // has its bubble and is written there, never on the live buffer again: the pill stood at the first
    // round's count until the turn ended or the page was loaded again.
    [Fact]
    public async Task EveryRoundOfALongReply_ShowsWhatItCost_ThoughItsAnswersShareOneMessage()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        var reply = await ReplyingAsync(client, transport);

        reply.Write(Call("m-1", "c1"));
        transport.Answer("GetConversationUsage", _first);
        reply.Write(Answer("c1"));
        await TestChat.Eventually(() => Usage(client) == _first);

        reply.Write(Call("m-2", "c2"));
        transport.Answer("GetConversationUsage", _second);
        reply.Write(Answer("c2"));
        await TestChat.Eventually(() => Usage(client) == _second);

        // What closes a message off says it again, and nothing new was counted.
        reply.Write(new ChatStreamMessage { MessageId = "m-3", Content = "Done" });
        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic["topic-1"].Content == "Done");
        await Eventually.Settle();
        Asked(transport).ShouldBe(3);
        reply.Release();
    }

    // A worker's rounds are paid for by the conversation that ran it, which its call can keep waiting for
    // minutes: the totals grow with each call the worker's own model made.
    [Fact]
    public async Task AWorkersCallAnswering_ShowsWhatTheWorkerHasCostSoFar()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        var reply = await ReplyingAsync(client, transport);
        reply.Write(Call("m-1", "c1"));
        transport.Answer("GetConversationUsage", _first);

        reply.Write(new ChatStreamMessage
        {
            MessageId = "answers",
            Tools = [new ToolCallStep { CallId = "c1", Steps = [new WorkerStep(0, Tool: new ToolCallStep { CallId = "w1", Name = "look", Result = "seen", Outcome = ToolCallOutcome.Done })] }]
        });

        await TestChat.Eventually(() => Usage(client) == _first);
        reply.Release();
    }

    // A phone asleep through a reply wakes on the conversation it already shows, opening nothing.
    [Fact]
    public async Task BecomingLiveAgainOnTheConversation_ShowsItsUsageAsItIsNow()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("GetConversationUsage", _first);
        Seed(client, open: "topic-1");
        await TestChat.Eventually(() => Usage(client) == _first);

        transport.Answer("GetConversationUsage", _second);
        await transport.RaiseReconnectingAsync(null);
        await transport.RaiseReconnectedAsync("connection-2");

        await TestChat.Eventually(() => Usage(client) == _second);
    }

    // Two answers on their way at once are not promised to land in the order they were asked. So there
    // are never two: what asks while one is on its way is answered by one more question after it,
    // however many asked.
    [Fact]
    public async Task WhateverAsksWhileAnAnswerIsOnItsWay_IsAnsweredByOneMoreQuestionAfterIt()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        var onItsWay = new TaskCompletionSource<ConversationUsage?>();
        transport.Answer("GetConversationUsage", _ => onItsWay.Task);
        Seed(client, open: "topic-1");
        await TestChat.Eventually(() => Asked(transport) == 1);

        client.Dispatcher.Dispatch(new StreamCompleted("topic-1"));
        client.Dispatcher.Dispatch(new StreamCompleted("topic-1"));
        await Eventually.Settle();
        Asked(transport).ShouldBe(1);

        transport.Answer("GetConversationUsage", _second);
        onItsWay.SetResult(_first);

        await TestChat.Eventually(() => Usage(client) == _second);
        Asked(transport).ShouldBe(2);
    }

    // A hub from before the count, or a conversation that stopped being this person's to see: the
    // page shows what it had and says nothing.
    [Fact]
    public async Task AHubThatRefusesTheQuestion_LeavesWhatWasShown()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("GetConversationUsage", _first);
        Seed(client, open: "topic-1");
        await TestChat.Eventually(() => Usage(client) == _first);
        transport.Answer("GetConversationUsage", _ => throw new Microsoft.AspNetCore.SignalR.HubException("Method does not exist."));

        await transport.RaiseReconnectingAsync(null);
        await transport.RaiseReconnectedAsync("connection-2");

        await TestChat.Eventually(() => Asked(transport) == 2);
        await Eventually.Settle();
        Usage(client).ShouldBe(_first);
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // The conversation open, asked about once, with a reply begun on it.
    private static async Task<GatedChatStream> ReplyingAsync(ScriptedChatClient client, FakeHubConnection transport)
    {
        Seed(client, open: "topic-1");
        await TestChat.Eventually(() => Asked(transport) == 1);
        var reply = new GatedChatStream();
        transport.Answer("SendMessage", _ => reply.Chunks());
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "look around"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));
        return reply;
    }

    private static ChatStreamMessage Call(string messageId, string callId) =>
        new() { MessageId = messageId, Tools = [new ToolCallStep { CallId = callId, Name = "look", Arguments = "{}" }] };

    private static ChatStreamMessage Answer(string callId) =>
        new() { MessageId = "answers", Tools = [new ToolCallStep { CallId = callId, Result = "seen", Outcome = ToolCallOutcome.Done }] };

    private static ConversationUsage? Usage(ScriptedChatClient client) =>
        client.Service<UsageStore>().State.ByTopic.GetValueOrDefault("topic-1");

    private static int Asked(FakeHubConnection transport) =>
        transport.Calls.Count(call => call.MethodName == "GetConversationUsage");

    private static void Seed(ScriptedChatClient client, string open)
    {
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded(
            [StoredTopic.FromMetadata(TestChat.Topic("topic-1")), StoredTopic.FromMetadata(TestChat.Topic("topic-2"))]));
        client.Dispatcher.Dispatch(new SelectTopic(open));
    }
}