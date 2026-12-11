using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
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

    private static void ScriptTheHub(ScriptedChatClient client, Task connecting)
    {
        var answers = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            var connection = answers();
            connection.StartBehavior = _ => connecting;
            connection.Answer("GetAgents", (IReadOnlyList<AgentCatalogEntry>)[LastVisits.Agent]);
            connection.Answer("GetTopicPageFiltered",
                new TopicPage([LastVisits.Topic("topic-3"), LastVisits.Topic("topic-2")], null));
            connection.Answer("GetHistory",
                (IReadOnlyList<ChatHistoryMessage>)[TestChat.HistoryMessage("m-9", "as the hub has it")]);
            return connection;
        };
    }
}