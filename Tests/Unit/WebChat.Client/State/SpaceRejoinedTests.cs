using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.State;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.State;

// The hub names the page's space on every connection, the first and each that comes back, since a
// connection is new to it. Joining the space the page is already in is not opening another one: what the
// person is reading there stays theirs. The whole client, because the join and what reacts to it are
// effects apart.
public sealed class SpaceRejoinedTests
{
    [Fact]
    public async Task AConnectionThatComesBack_LeavesTheArchiveOnScreen()
    {
        await using var client = await OpenedAsync();
        client.Dispatcher.Dispatch(new ShowArchivedTopics(true));

        await ComeBackAsync(client);

        client.Topics.State.ShowingArchived.ShouldBeTrue();
        await Tests.Eventually.Until(
            () => client.Topics.State.Topics.Select(t => t.TopicId).SequenceEqual(["topic-archived"]),
            "the archive to be read again");
    }

    // The topics of a space the household removed are listed with the default one's, for a page the hub has
    // in it: a list the catch-up read ahead of the join has none of them.
    [Fact]
    public async Task AConnectionThatComesBack_ReadsTheListAgainOnceTheSpaceIsJoined()
    {
        await using var client = await OpenedAsync();

        await ComeBackAsync(client);

        await Tests.Eventually.Until(
            () => client.Transport.Calls.SkipWhile(c => c.MethodName != "JoinSpace").Any(c => c.MethodName == "GetTopicPageFiltered"),
            "the list to be read once more");
    }

    [Fact]
    public async Task AConnectionThatComesBack_LeavesTheSearchOnScreen()
    {
        await using var client = await OpenedAsync();
        client.Dispatcher.Dispatch(new SearchTopics("boiler"));

        await ComeBackAsync(client);

        client.Topics.State.SearchQuery.ShouldBe("boiler");
    }

    // A notification opens the conversation it names on that conversation's agent, which is nobody's pick
    // and so not remembered: chosen again as the phone woke, the space's own agent closed the conversation.
    [Fact]
    public async Task AConnectionThatComesBack_LeavesTheConversationANotificationOpened()
    {
        await using var client = await OpenedAsync("http://localhost/?agent=agent-2&topic=topic-9");
        await Tests.Eventually.Until(() => client.Topics.State.SelectedTopicId == "topic-9", "the conversation to be opened");

        await ComeBackAsync(client);

        client.Topics.State.SelectedAgentId.ShouldBe("agent-2");
        client.Topics.State.SelectedTopicId.ShouldBe("topic-9");
    }

    // What the device kept is on screen before the hub names its space, so that is no other space either.
    // Taken for one, the space's own agent was opened and its list read first, and the first list is the one
    // the address's conversation is looked for in.
    [Fact]
    public async Task ANotificationTappedOverAKeptVisit_OpensTheConversationItNames()
    {
        await using var client = await OpenedAsync(
            "http://localhost/?agent=agent-2&topic=topic-9",
            LastVisits.Of("topic-1", "topic-1"));

        await Tests.Eventually.Until(() => client.Topics.State.SelectedTopicId is not null, "a conversation to be opened");
        client.Topics.State.SelectedTopicId.ShouldBe("topic-9");
        client.Topics.State.SelectedAgentId.ShouldBe("agent-2");
    }

    private static async Task<ScriptedChatClient> OpenedAsync(string address = "http://localhost/", LastVisit? kept = null)
    {
        var client = new ScriptedChatClient(address);
        var connecting = new TaskCompletionSource();
        var answerDefaults = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            var connection = answerDefaults();
            connection.StartBehavior = _ => connecting.Task;
            connection.Answer("GetAgents", (IReadOnlyList<AgentCatalogEntry>)
            [
                new AgentCatalogEntry("agent-1", "Agent One", null) { IsHouseholdDefault = true },
                new AgentCatalogEntry("agent-2", "Agent Two", null)
            ]);
            connection.Answer("GetTopicPageFiltered", (object?[] args) => new TopicPage(
            [
                (args[0], args[4]) switch
                {
                    ("agent-2", _) => TestChat.Topic("topic-9", 19, 29, "agent-2"),
                    (_, true) => TestChat.Topic("topic-archived"),
                    _ => TestChat.Topic("topic-1")
                }
            ], null));
            return connection;
        };
        client.Accounts.SignedIn = LastVisits.Olga;
        if (kept is not null)
        {
            client.LastVisit.Kept[LastVisit.KeyOf(kept.Slug)] = LastVisitJson.Write(kept);
        }

        client.Dispatcher.Dispatch(new Initialize());
        await Tests.Eventually.Until(
            () => client.Topics.State.Topics.Count == (kept?.Topics.Count ?? 0), "the kept visit to be drawn");
        connecting.SetResult();
        await Tests.Eventually.Until(
            () => client.Transport.Calls.Any(c => c.MethodName == "GetSpacesAndApps"), "the first load to end");
        return client;
    }

    private static async Task ComeBackAsync(ScriptedChatClient client)
    {
        await client.LiveConnection.RenewAsync();
        await Tests.Eventually.Until(
            () => client.Transport.Calls.Any(c => c.MethodName == "JoinSpace"), "the space to be joined again");
        await Tests.Eventually.Settle();
    }
}