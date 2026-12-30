using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.State;

// The app opened again, through everything the client runs: what the device kept is on screen before
// the connection exists, nothing is said about a hub not yet reached, and the hub's answers then take
// its place — the conversation left open included, which is opened for real once it can be.
public sealed class ColdStartTests
{
    [Fact]
    public async Task TheLastVisit_IsOnScreenBeforeTheConnection_AndTheHubsAnswersReplaceIt()
    {
        await using var client = new ScriptedChatClient();
        var connecting = new TaskCompletionSource();
        ScriptTheHub(client, connecting.Task);
        client.Accounts.SignedIn = LastVisits.Olga;
        client.LastVisit.Kept[LastVisit.KeyOf("default")] =
            LastVisitJson.Write(LastVisits.Of("topic-2", "topic-1", "topic-2"));
        client.LastVisit.Kept[KeptConversation.KeyOf("topic-2")] =
            LastVisitJson.Write(LastVisits.Kept("topic-2", "as it was left"));

        client.Dispatcher.Dispatch(new Initialize());

        await Tests.Eventually.Until(() => client.Topics.State.SelectedTopicId == "topic-2", "the last visit to be drawn");
        client.Topics.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-1", "topic-2"]);
        client.Messages.State.MessagesByTopic["topic-2"].Single().Content.ShouldBe("as it was left");
        client.Connection.State.Epoch.ShouldBe(0);

        connecting.SetResult();

        await Tests.Eventually.Until(
            () => client.Messages.State.MessagesByTopic["topic-2"].Single().Content == "as the hub has it",
            "the hub's history to replace the device's copy");
        await Tests.Eventually.Until(
            () => client.Topics.State.Topics.Select(t => t.TopicId).SequenceEqual(["topic-3", "topic-2"]),
            "the hub's list to replace the device's");
        client.Topics.State.SelectedTopicId.ShouldBe("topic-2");
        client.Messages.State.RestoredTopics.ShouldBeEmpty();
        client.Transport.Calls.ShouldContain(c => c.MethodName == "StartSession");
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // The conversation's own pick is kept with it, so what is sent from the restored page runs on it.
    [Fact]
    public async Task TheLastVisit_KeepsEachConversationsModel()
    {
        await using var client = new ScriptedChatClient();
        ScriptTheHub(client, new TaskCompletionSource().Task);
        client.Accounts.SignedIn = LastVisits.Olga;
        var pick = new AgentConfigPatch { Model = "picked/now", ReasoningEffort = "high" };
        var visit = LastVisits.Of("topic-2", "topic-1", "topic-2");
        client.LastVisit.Kept[LastVisit.KeyOf("default")] = LastVisitJson.Write(visit with
        {
            Topics = [visit.Topics[0], visit.Topics[1] with { ConfigPatch = pick }]
        });
        client.LastVisit.Kept[KeptConversation.KeyOf("topic-2")] =
            LastVisitJson.Write(LastVisits.Kept("topic-2", "as it was left"));

        client.Dispatcher.Dispatch(new Initialize());

        await Tests.Eventually.Until(() => client.Topics.State.SelectedTopicId == "topic-2", "the last visit to be drawn");
        client.Topics.State.Find("topic-2")!.ConfigPatch.ShouldBe(pick);
        client.Topics.State.Find("topic-1")!.ConfigPatch.ShouldBeNull();
    }

    // The first minute on a train: the app opens on what it kept and the hub never comes. Nothing is
    // said for it, since nothing the person did went anywhere.
    [Fact]
    public async Task AStartTheHubNeverAnswers_ShowsTheLastVisit_AndSaysNothing()
    {
        await using var client = new ScriptedChatClient();
        ScriptTheHub(client, new TaskCompletionSource().Task);
        client.Accounts.ThrowOnGetSignedIn = new HttpRequestException("unreachable");
        client.LastVisit.Kept[LastVisit.KeyOf("default")] =
            LastVisitJson.Write(LastVisits.Of("topic-2", "topic-1", "topic-2"));
        client.LastVisit.Kept[KeptConversation.KeyOf("topic-2")] =
            LastVisitJson.Write(LastVisits.Kept("topic-2", "as it was left"));

        client.Dispatcher.Dispatch(new Initialize());

        await Tests.Eventually.Until(() => client.Topics.State.SelectedTopicId == "topic-2", "the last visit to be drawn");
        await Tests.Eventually.Settle();
        client.UserIdentity.State.SignedIn!.UserId.ShouldBe("olga");
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // The app closed on a long reply and opened again while it is still being written. The hub's history
    // holds nothing of a turn until it ends: drawn as it was read, it took the question and the reply off
    // the page for the round trips it took to ask what was running. The device's copy stays, its reply in
    // flight, until the conversation can be drawn whole. The list names a running reply only on its first
    // page, so it is found either way.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReplyStillRunning_IsNeverOffTheScreen_FromTheDevicesCopyToTheHubs(bool theListNamesIt)
    {
        await using var client = new ScriptedChatClient();
        var connecting = new TaskCompletionSource();
        ScriptTheHub(client, connecting.Task, transport => ScriptARunningReply(transport, theListNamesIt));
        LeaveMidReply(client);

        client.Dispatcher.Dispatch(new Initialize());

        await Tests.Eventually.Until(
            () => client.Streaming.State.StreamingTopics.Contains("topic-2"), "the reply to be drawn in flight");
        Shown(client).ShouldBe(["as it was", "the question", "half a"]);

        using var drawn = new Drawn(client);
        connecting.SetResult();

        await Tests.Eventually.Until(
            () => Shown(client).SequenceEqual(["as the hub has it", "the question", "half a reply"]),
            "the hub's conversation to be drawn with its running reply");
        await Tests.Eventually.Settle();
        drawn.EveryState.Distinct().ShouldBe(
            ["as it was|the question|half a", "as the hub has it|the question|half a reply"]);
        drawn.EverIdle.ShouldBeFalse();
        client.Messages.State.RestoredTopics.ShouldBeEmpty();
        client.Transport.Calls.ShouldContain(c => c.MethodName == "StartSession");
        client.Transport.Calls.Count(c => c.MethodName == "GetHistoryOutline").ShouldBe(1);
    }

    // A turn begun after the copy was kept, from another device: the copy says nothing of it, and stays
    // until the hub's conversation is drawn with it.
    [Fact]
    public async Task AReplyBegunSinceTheCopyWasKept_IsDrawnWithTheConversation_InOneStep()
    {
        await using var client = new ScriptedChatClient();
        var connecting = new TaskCompletionSource();
        ScriptTheHub(client, connecting.Task, transport => ScriptARunningReply(transport, theListNamesIt: false));
        LeaveMidReply(client, running: false);
        client.Dispatcher.Dispatch(new Initialize());
        await Tests.Eventually.Until(() => client.Topics.State.SelectedTopicId == "topic-2", "the last visit to be drawn");
        client.Streaming.State.StreamingTopics.ShouldBeEmpty();

        using var drawn = new Drawn(client);
        connecting.SetResult();

        await Tests.Eventually.Until(
            () => client.Streaming.State.StreamingTopics.Contains("topic-2") && Shown(client)[^1] == "half a reply",
            "the running reply to be drawn");
        await Tests.Eventually.Settle();
        drawn.EveryState.Distinct().ShouldBe(
            ["as it was|the question|half a", "as the hub has it|the question|half a reply"]);
    }

    // The reply ended while the app was closed: what the copy shows in flight is over, and the whole
    // conversation takes its place at once.
    [Fact]
    public async Task AReplyThatEndedMeanwhile_IsInFlightUntilTheHubsConversationIsDrawn()
    {
        await using var client = new ScriptedChatClient();
        var connecting = new TaskCompletionSource();
        ScriptTheHub(client, connecting.Task);
        LeaveMidReply(client);
        client.Dispatcher.Dispatch(new Initialize());
        await Tests.Eventually.Until(
            () => client.Streaming.State.StreamingTopics.Contains("topic-2"), "the reply to be drawn in flight");

        using var drawn = new Drawn(client);
        connecting.SetResult();

        await Tests.Eventually.Until(
            () => client.Streaming.State.StreamingTopics.IsEmpty, "the reply to be found over");
        drawn.EveryState.Distinct().ShouldBe(["as it was|the question|half a", "as the hub has it"]);
        client.Service<TopicStreams>().AwaitingTheirWire.ShouldBeEmpty();
    }

    // The person opened another conversation before the hub answered: the one left mid-reply is not the
    // open one any more, and is still asked about, or its row would show a reply running for good.
    [Fact]
    public async Task AReplyThatEndedMeanwhile_InAConversationNoLongerOpen_IsFoundOverToo()
    {
        await using var client = new ScriptedChatClient();
        var connecting = new TaskCompletionSource();
        ScriptTheHub(client, connecting.Task);
        LeaveMidReply(client);
        client.Dispatcher.Dispatch(new Initialize());
        await Tests.Eventually.Until(
            () => client.Streaming.State.StreamingTopics.Contains("topic-2"), "the reply to be drawn in flight");

        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        connecting.SetResult();

        await Tests.Eventually.Until(
            () => client.Streaming.State.StreamingTopics.IsEmpty, "the reply to be found over");
    }

    // The first connection failed and the client's own retry made it: the hub is asked by the recovery
    // from an interruption, which read the open conversation's history and drew it as it was.
    [Fact]
    public async Task AStartWhoseFirstConnectionFailed_AlsoDrawsTheRunningReplyWithTheConversation()
    {
        await using var client = new ScriptedChatClient();
        ScriptTheHub(client, Task.CompletedTask, transport => ScriptARunningReply(transport, theListNamesIt: false));
        LeaveMidReply(client, running: false);
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(LastVisits.Restored("topic-2", "topic-1", "topic-2") with
        {
            Open = LastVisitJson.ReadConversation(client.LastVisit.Kept[KeptConversation.KeyOf("topic-2")])
        });

        using var drawn = new Drawn(client);
        await client.Transport.RaiseReconnectedAsync("connection-2");

        await Tests.Eventually.Until(
            () => client.Streaming.State.StreamingTopics.Contains("topic-2") && Shown(client)[^1] == "half a reply",
            "the running reply to be drawn");
        await Tests.Eventually.Settle();
        drawn.EveryState.Distinct().ShouldBe(
            ["as it was|the question|half a", "as the hub has it|the question|half a reply"]);
    }

    // Deleted, or no longer this person's to see, since the device kept it: the hub says so, and what the
    // device kept of it is not left on screen as if it were still there.
    [Fact]
    public async Task AKeptConversationTheHubRefuses_IsTakenOffThePage()
    {
        await using var client = new ScriptedChatClient();
        var connecting = new TaskCompletionSource();
        ScriptTheHub(client, connecting.Task, transport =>
        {
            transport.Answer("GetRankedTopicPage", new TopicPage([LastVisits.Topic("topic-3")], null));
            transport.Answer("GetStreamState", _ => throw new HubException(TopicRefusals.NoSuchConversation));
        });
        LeaveMidReply(client);
        client.Dispatcher.Dispatch(new Initialize());
        await Tests.Eventually.Until(() => client.Topics.State.SelectedTopicId == "topic-2", "the last visit to be drawn");

        connecting.SetResult();

        // All of it waited for: one action closes it, which the stores take one after another.
        await Tests.Eventually.Until(
            () => client.Transport.Calls.Any(c => c.MethodName == "GetStreamState")
                  && client.Topics.State.SelectedTopicId is null
                  && !client.Messages.State.MessagesByTopic.ContainsKey("topic-2")
                  && client.Messages.State.RestoredTopics.Count == 0
                  && client.Streaming.State.StreamingTopics.Count == 0, "the conversation to be closed, with all that was kept of it");
        client.Topics.State.Find("topic-2").ShouldBeNull();
    }

    // Every state of the open conversation the stores passed through, as its rows: what was kept of it and
    // the words on the live buffer after them.
    private sealed class Drawn : IDisposable
    {
        private readonly List<string> _states = [];
        private readonly Lock _lock = new();
        private readonly IDisposable _watching;

        public Drawn(ScriptedChatClient client) => _watching = client.Messages.StateObservable.Subscribe(_ =>
        {
            lock (_lock)
            {
                _states.Add(string.Join('|', Shown(client)));
                EverIdle |= !client.Streaming.State.StreamingTopics.Contains("topic-2");
            }
        });

        public bool EverIdle { get; private set; }

        public IReadOnlyList<string> EveryState
        {
            get
            {
                lock (_lock)
                {
                    return [.. _states];
                }
            }
        }

        public void Dispose() => _watching.Dispose();
    }

    private static IReadOnlyList<string> Shown(ScriptedChatClient client) =>
        client.Messages.State.MessagesByTopic.GetValueOrDefault("topic-2", []).Select(m => m.Content).ToList();

    private static void LeaveMidReply(ScriptedChatClient client, bool running = true)
    {
        client.Accounts.SignedIn = LastVisits.Olga;
        client.LastVisit.Kept[LastVisit.KeyOf("default")] =
            LastVisitJson.Write(LastVisits.Of("topic-2", "topic-1", "topic-2"));
        client.LastVisit.Kept[KeptConversation.KeyOf("topic-2")] = LastVisitJson.Write(new KeptConversation(
            LastVisit.CurrentVersion, "topic-2",
            [
                new ChatMessageModel { Role = "assistant", Content = "as it was", MessageId = "m-9" },
                new ChatMessageModel { Role = "user", Content = "the question", SenderId = "olga" },
                new ChatMessageModel { Role = "assistant", Content = "half a", MessageId = "m-10" }
            ], running));
    }

    private static void ScriptARunningReply(FakeHubConnection transport, bool theListNamesIt)
    {
        transport.Answer("GetRankedTopicPage", new TopicPage(
            [LastVisits.Topic("topic-3"), LastVisits.Topic("topic-2")], null, theListNamesIt ? ["topic-2"] : []));
        transport.Answer("GetStreamState", new StreamState(
            true,
            [
                new ChatStreamMessage { Content = "the question", UserMessage = new UserMessageInfo("olga", null) },
                new ChatStreamMessage { Content = "half a reply", MessageId = "m-10" }
            ],
            "m-10", "the question", "olga"));
        transport.Answer("ResumeStreamFrom", _ => new GatedChatStream { Opening = null }.Chunks());
    }

    private static void ScriptTheHub(
        ScriptedChatClient client, Task connecting, Action<FakeHubConnection>? andThen = null)
    {
        var answers = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            var connection = answers();
            connection.StartBehavior = _ => connecting;
            connection.Answer("GetAgents", (IReadOnlyList<AgentCatalogEntry>)[LastVisits.Agent]);
            connection.Answer("GetRankedTopicPage",
                new TopicPage([LastVisits.Topic("topic-3"), LastVisits.Topic("topic-2")], null));
            connection.Answer("GetHistoryOutline",
                (IReadOnlyList<ChatHistoryMessage>)[TestChat.HistoryMessage("m-9", "as the hub has it")]);
            andThen?.Invoke(connection);
            return connection;
        };
    }
}