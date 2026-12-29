using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.State;

// Started by words or by a file, a conversation is started one way, so each case is asked of both.
public sealed class NewConversationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Started_ItIsTheStartersOwn_HeldByTheHub_AndOpenAndEmptyOnScreen(bool byFile)
    {
        await using var client = await ReadyAsync();
        client.Dispatcher.Dispatch(new SetAgentSettings("agent-1", new AgentModelSettings("picked/now", null)));

        var topic = (await StartAsync(client, byFile)).ShouldBeOfType<ConversationStart.Started>().Topic;

        client.Topics.State.Topics.ShouldHaveSingleItem().ShouldBeSameAs(topic);
        client.Topics.State.SelectedTopicId.ShouldBe(topic.TopicId);
        client.Messages.State.MessagesByTopic[topic.TopicId].ShouldBeEmpty();
        client.Transport.Calls.Select(c => c.MethodName).Where(m => m is "StartSession" or "SaveTopic").Take(2)
            .ShouldBe(["StartSession", "SaveTopic"]);
        var save = client.Transport.Calls.Single(c => c.MethodName == "SaveTopic").Arguments;
        save[1].ShouldBe(true);
        var saved = save[0].ShouldBeOfType<TopicMetadata>();
        saved.ShouldBe(topic.ToMetadata());
        new ConversationIdentity(saved.ChatId, saved.ThreadId).ShouldBe(ConversationIdGenerator.CreateFor(saved.TopicId));
        saved.CreatedAt.ShouldBe(client.Clock.GetUtcNow());
        (saved.AgentId, saved.SpaceSlug, saved.OwnerId, saved.TenantId, saved.ConfigPatch)
            .ShouldBe(("agent-1", SpaceConfig.DefaultSlug, "olga", "home", new AgentConfigPatch { Model = "picked/now" }));
    }

    [Theory]
    [InlineData("hello", "hello")]
    [InlineData("12345678901234567890123456789012345678901234567890", "12345678901234567890123456789012345678901234567890")]
    [InlineData("12345678901234567890123456789012345678901234567890 and on", "12345678901234567890123456789012345678901234567890...")]
    public async Task StartedByWords_ItIsNamedAfterThem_CutShort(string words, string name)
    {
        await using var client = await ReadyAsync();

        var started = await client.Service<NewConversation>().StartWithWordsAsync(words, client.Service<OpenConversation>().Shown);

        var topic = started.ShouldBeOfType<ConversationStart.Started>().Topic;
        (topic.Name, topic.NameIsAStandIn).ShouldBe((name, false));
    }

    // Marked as the file's, so the first words typed take the name over.
    [Fact]
    public async Task StartedByAFile_ItIsNamedAfterTheFile_AndMarkedSo()
    {
        await using var client = await ReadyAsync();

        var started = await client.Service<NewConversation>().StartWithFileAsync("notes.txt", client.Service<OpenConversation>().Shown);

        var topic = started.ShouldBeOfType<ConversationStart.Started>().Topic;
        (topic.Name, topic.NameIsAStandIn).ShouldBe(("notes.txt", true));
    }

    // Started while the list shows another person's, it is the starter's own: the list moves to theirs, once
    // the server holds it, so it is listed there.
    [Theory]
    [InlineData(true, "fran", true)]
    [InlineData(false, "fran", true)]
    [InlineData(true, null, false)]
    [InlineData(false, null, false)]
    public async Task Started_TheListMovesToTheStartersOwn_OnlyFromOneThatWouldNotShowIt(
        bool byFile, string? listing, bool moves)
    {
        await using var client = await ReadyAsync();
        client.Dispatcher.Dispatch(new FilterTopics(listing is null ? TopicFilter.Mine : TopicFilter.Of(listing)));
        var savedBy = new List<bool>();
        using var _ = client.Service<global::WebChat.Client.State.Dispatcher>().RegisterHandler<ChooseTopicFilter>(chosen =>
        {
            chosen.Filter.ShouldBe(TopicFilter.Mine);
            savedBy.Add(client.Transport.Calls.Any(c => c.MethodName == "SaveTopic"));
        });

        (await StartAsync(client, byFile)).ShouldBeOfType<ConversationStart.Started>();

        savedBy.ShouldBe(moves ? [true] : []);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refused_IsSaidAsThat_AndNothingIsSavedOrShown(bool byFile)
    {
        await using var client = await ReadyAsync();
        client.Transport.Answer("StartSession", false);

        (await StartAsync(client, byFile)).ShouldBeOfType<ConversationStart.Refused>();

        client.Transport.Calls.ShouldNotContain(c => c.MethodName == "SaveTopic");
        ShouldShowNone(client);
    }

    // A new topic is the hub's only once SaveTopic reaches it: no other call saves one. A save a renewal cut
    // off left the row on screen over a conversation no list would ever hold again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASaveCutOff_AndTheConnectionNotBack_IsNotLive_AndNothingIsShown(bool byFile)
    {
        await using var client = await ReadyAsync();
        client.CutOffTheSave(client.LoseTheServer);

        var starting = StartAsync(client, byFile);
        await client.GiveUpRebuildingAsync();

        (await starting).ShouldBeOfType<ConversationStart.NotLive>();
        ShouldShowNone(client);
    }

    // Access changes come in bursts (an owner saving several people, a sibling test making three), and each
    // renews the connection: the save made again once live was cut off by the next renewal, over a
    // conversation the hub may have held, where starting again made a second. The same one is saved again for
    // as long as the connection keeps coming back.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 2)]
    public async Task ASaveCutOffByRenewals_IsMadeAgainOnceLive_ForTheOneConversation(bool byFile, int renewals)
    {
        await using var client = await ReadyAsync();
        client.CutOffTheSaveByRenewals(renewals);

        var topic = (await StartAsync(client, byFile)).ShouldBeOfType<ConversationStart.Started>().Topic;

        client.Topics.State.Topics.ShouldHaveSingleItem().TopicId.ShouldBe(topic.TopicId);
        Saved(client).ShouldBe(Enumerable.Repeat(topic.TopicId, renewals + 1));
    }

    // A connection that keeps coming back only to be cut off is given up on, not tried for good.
    [Fact]
    public async Task ASaveEveryRenewalCutsOff_IsNotLiveAfterItsTries()
    {
        await using var client = await ReadyAsync();
        client.CutOffTheSaveByRenewals(int.MaxValue);

        (await StartAsync(client, byFile: false)).ShouldBeOfType<ConversationStart.NotLive>();

        Saved(client).Count.ShouldBe(6);
        ShouldShowNone(client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithNoAgentPicked_NothingIsAskedOfTheHub(bool byFile)
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();

        (await StartAsync(client, byFile)).ShouldBeOfType<ConversationStart.NotLive>();

        client.Transport.Calls.ShouldNotContain(c => c.MethodName == "StartSession");
        ShouldShowNone(client);
    }

    private static Task<ConversationStart> StartAsync(ScriptedChatClient client, bool byFile) =>
        byFile
            ? client.Service<NewConversation>().StartWithFileAsync("notes.txt", client.Service<OpenConversation>().Shown)
            : client.Service<NewConversation>().StartWithWordsAsync("hello", client.Service<OpenConversation>().Shown);

    private static void ShouldShowNone(ScriptedChatClient client)
    {
        client.Topics.State.Topics.ShouldBeEmpty();
        client.Topics.State.SelectedTopicId.ShouldBeNull();
        client.Messages.State.MessagesByTopic.ShouldBeEmpty();
    }

    private static IReadOnlyList<string> Saved(ScriptedChatClient client) =>
        [.. client.Factory.Created.SelectMany(c => c.Calls)
            .Where(c => c.MethodName == "SaveTopic")
            .Select(c => ((TopicMetadata)c.Arguments[0]!).TopicId)];

    private static async Task<ScriptedChatClient> ReadyAsync()
    {
        var client = new ScriptedChatClient();
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("olga", "Olga", null, "home", ["member", "sees-all"])));
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        return client;
    }
}