using System.Collections.Concurrent;
using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Integration.McpChannelSignalR;

// A side chat is opened beside a conversation, for whoever sees that one, and is its opener's alone.
public sealed partial class ChatHubTopicVisibilityTests
{
    private const string SideChatNews = "OnSideChatChanged";

    [Fact]
    public async Task ASideChat_IsItsOpenersAlone_KeptBesideTheMainChat_AndHoldsWhatWasSaidThere()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var pick = new AgentConfigPatch { Model = "fran/pick" };
        var main = await SharedTopicAsync(fran, "Plum jam");
        await fran.InvokeAsync("SetTopicConfig", main.AgentId, main.ChatId, main.TopicId, pick);
        await SaysAsync(main, ("u1", ChatRole.User, "how much sugar?"), ("a1", ChatRole.Assistant, "half its weight"));

        var side = (await StartSideAsync(laura, main, "And for figs?")).Topic;

        (side.OwnerId, side.TenantId, side.Shared, side.OwnerName, side.Name, side.MessageCount).ShouldBe((Laura, Home, false, "Laura", "And for figs?", 0));
        side.SideOf.ShouldBe(new SideChatOf(main.TopicId, Conversation(main)));
        side.ConfigPatch.ShouldBe(pick);
        (await LineAsync(side)).Select(m => (m.Text, m.IsInherited())).ShouldBe([("how much sugar?", true), ("half its weight", true)]);
        (await laura.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistoryOutline", side.AgentId, side.ChatId, side.ThreadId)).ShouldBeEmpty();

        (await SidesAsync(laura, main)).ShouldBe([side.TopicId]);
        (await SidesAsync(fran, main)).ShouldBeEmpty();
        (await RankedAsync(laura)).ShouldBe([main.TopicId]);
        (await ListAsync(laura)).ShouldBe([main.TopicId]);
        (await Should.ThrowAsync<HubException>(() => Call("GetHistory", fran, side))).Message.ShouldContain("No such conversation");
    }

    // The page chose the id, so a start whose answer was lost is asked for again without making a second.
    [Fact]
    public async Task ASideChatAskedForAgain_IsTheSameOne_AndAnotherPersonsIdOpensNothing()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var main = await SharedTopicAsync(fran, "Plum jam");
        await SaysAsync(main, ("u1", ChatRole.User, "how much sugar?"));
        var id = ConversationIdGenerator.NewTopicId();

        var first = (await StartSideAsync(fran, main, "Figs", id)).Topic;
        await SaysAsync(first, ("s1", ChatRole.User, "and for figs?"));
        var again = (await StartSideAsync(fran, main, "Figs", id)).Topic;

        (again.TopicId, again.CreatedAt).ShouldBe((first.TopicId, first.CreatedAt));
        (await LineAsync(first)).Select(m => m.Text).ShouldBe(["how much sugar?", "and for figs?"]);
        (await SidesAsync(fran, main)).ShouldBe([id]);
        (await Should.ThrowAsync<HubException>(() => StartSideAsync(laura, main, "Mine", id))).Message.ShouldContain("No such conversation");
        (await Should.ThrowAsync<HubException>(() => StartSideAsync(fran, main, "Mine", main.TopicId))).Message.ShouldContain("No such conversation");
    }

    // It is reached through the main chat alone, so it is neither listed by itself nor opened beside.
    [Fact]
    public async Task ASideChat_OpensNone_AndIsNeitherSharedNorArchivedByItself()
    {
        var fran = await ConnectAsync(Fran);
        var side = (await StartSideAsync(fran, await StartTopicAsync(fran, "Plum jam"), "Figs")).Topic;

        (await Should.ThrowAsync<HubException>(() => StartSideAsync(fran, side, "Quinces"))).Message.ShouldContain(TopicRefusals.SideChat);
        (await Should.ThrowAsync<HubException>(() => Call("SetTopicShared", fran, side))).Message.ShouldContain(TopicRefusals.SideChat);
        (await Should.ThrowAsync<HubException>(() => Call("SetTopicArchived", fran, side))).Message.ShouldContain(TopicRefusals.SideChat);
    }

    // Beside what a conversation is opened is the hub's to say: a page's word would hang it under any topic it names.
    [Fact]
    public async Task ATopicSavedAsASideChat_IsAnOrdinaryOne()
    {
        var fran = await ConnectAsync(Fran);
        var topicId = ConversationIdGenerator.NewTopicId();
        var identity = ConversationIdGenerator.CreateFor(topicId);

        await fran.InvokeAsync("SaveTopic",
            new TopicMetadata(topicId, identity.ChatId, identity.ThreadId, _agent, "Figs", DateTimeOffset.UtcNow, null,
                SideOf: new SideChatOf("t-main", "1:2")), true);

        (await RankedAsync(fran)).ShouldBe([topicId]);
    }

    // An installed page draws a row for any topic it is told of, so a side chat is told of under a name of its own.
    [Fact]
    public async Task ItsNews_IsToldToItsOpener_AndNeverAsATopicOfTheList()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var main = await SharedTopicAsync(fran, "Plum jam");
        var told = new ConcurrentQueue<(string Page, string Method, TopicChangeType Change, string Topic)>();
        foreach (var (page, connection) in new[] { ("fran", fran), ("laura", laura) })
        {
            foreach (var method in new[] { "OnTopicChanged", SideChatNews })
            {
                connection.On<TopicChangedNotification>(method, n => told.Enqueue((page, method, n.ChangeType, n.TopicId)));
            }
        }

        var side = (await StartSideAsync(fran, main, "Figs")).Topic;
        await fran.InvokeAsync("SaveTopic", side with { Name = "Fig jam" }, false);
        await fran.InvokeAsync("DeleteTopic", side.AgentId, side.TopicId, side.ChatId, side.ThreadId);

        await Eventually.Until(() => told.Count == 3, "Fran's page to be told");
        await Eventually.Settle();
        told.ShouldBe([
            ("fran", SideChatNews, TopicChangeType.Created, side.TopicId), ("fran", SideChatNews, TopicChangeType.Updated, side.TopicId),
            ("fran", SideChatNews, TopicChangeType.Deleted, side.TopicId)
        ]);
        (await SidesAsync(fran, main)).ShouldBeEmpty();
    }

    // Nothing else would ever lead to one again, whoever opened it.
    [Fact]
    public async Task DeletingTheMainChat_TakesEverySideChatWithIt()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var main = await SharedTopicAsync(fran, "Plum jam");
        await SaysAsync(main, ("u1", ChatRole.User, "how much sugar?"));
        TopicMetadata[] sides =
        [
            (await StartSideAsync(fran, main, "Figs")).Topic, (await StartSideAsync(laura, main, "Quinces")).Topic
        ];
        var goneAtLauras = new ConcurrentQueue<string>();
        laura.On<TopicChangedNotification>(SideChatNews, n => goneAtLauras.Enqueue(n.TopicId));

        await fran.InvokeAsync("DeleteTopic", main.AgentId, main.TopicId, main.ChatId, main.ThreadId);

        foreach (var side in sides)
        {
            (await _store.GetTopicAsync(Home, _agent, side.ChatId, side.TopicId)).ShouldBeNull();
            (await LineAsync(side)).ShouldBeEmpty();
        }

        await Eventually.Until(() => goneAtLauras.Contains(sides[1].TopicId), "Laura's page to be told");
    }

    // Each message is told what went on in the main chat since the side chat last read it, the reply being written
    // there with it, and the next goes on from there.
    [Fact]
    public async Task AMessageInASideChat_IsToldWhatWentOnInTheMainChatSince()
    {
        var fran = await ConnectAsync(Fran);
        var main = await StartTopicAsync(fran, "Plum jam");
        await SaysAsync(main, ("u1", ChatRole.User, "how much sugar?"));
        var side = await OpenSideAsync(fran, main);

        await SaysAsync(main, ("a1", ChatRole.Assistant, "half its weight"));
        _streams.GetOrCreateStream(main.TopicId, "and pectin?", Fran);
        await _streams.WriteMessageAsync(main.TopicId, new ChatStreamMessage { Content = "a sour apple will", MessageId = "m2" });
        var first = await SentAsync(fran, side, "what does it say?");

        first.SideChat.ShouldBe(new SideChatNote("a1", "assistant: half its weight\nassistant: a sour apple will", Replying: true));

        await SaysAsync(side, ("s1", ChatRole.User, "what does it say?", first.SideChat));
        _streams.CancelStream(main.TopicId);
        await SaysAsync(main, ("a2", ChatRole.Assistant, "a sour apple will do"));
        var second = await SentAsync(fran, side, "and now?");

        second.SideChat.ShouldBe(new SideChatNote("a2", "assistant: a sour apple will do", Replying: false));
        (await SentAsync(fran, main, "thanks")).SideChat.ShouldBeNull();
    }

    // A side chat outlives its opener's right to the main chat, and tells them nothing more of it.
    [Fact]
    public async Task AMessageInASideChat_IsToldNothingOfAMainChatItsSenderNoLongerSees()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var main = await SharedTopicAsync(fran, "Plum jam");
        var side = await OpenSideAsync(laura, main);
        await fran.InvokeAsync("SetTopicShared", main.AgentId, main.ChatId, main.TopicId, false);
        await SaysAsync(main, ("a1", ChatRole.Assistant, "Fran's own business"));

        (await SentAsync(laura, side, "what does it say?")).SideChat.ShouldBe(new SideChatNote(null, null, false));
    }

    // A file the composer already held is the main chat's, which no other conversation's message may name.
    [Fact]
    public async Task TheComposersFiles_GoIntoTheSideChatAsItsOwn()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var main = await StartTopicAsync(fran, "Plum jam");
        var file = await KeepFileAsync(new AgentKey(Conversation(main), _agent));

        var (side, files) = await StartSideAsync(fran, main, "What is this?", files: [file]);

        var copy = files.ShouldHaveSingleItem();
        copy.ShouldBe(file with { Id = copy.Id });
        copy.Id.ShouldNotBe(file.Id);
        await fran.InvokeAsync<bool>("StartSession", side.AgentId, side.TopicId, side.ChatId, side.ThreadId, side.Name);
        (await SentAsync(fran, side, "this one", [copy])).Attachments.ShouldBe([copy]);

        var lauras = await StartTopicAsync(laura, "Laura's");
        (await Should.ThrowAsync<HubException>(() => StartSideAsync(laura, lauras, "Mine now", files: [file])))
            .Message.ShouldContain(TopicRefusals.NotYourFiles);
        (await SidesAsync(laura, lauras)).ShouldBeEmpty();
    }

    // The side chat asks what the main chat would ask, of the same person.
    [Fact]
    public async Task ApprovalsWaivedInTheMainChat_AreWaivedInTheSideChat_ForWhoeverWaivedThem()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var main = await SharedTopicAsync(fran, "Plum jam");
        await fran.InvokeAsync("SetApprovalsWaived", main.AgentId, main.ChatId, main.TopicId, true);

        var frans = (await StartSideAsync(fran, main, "Figs")).Topic;
        var lauras = (await StartSideAsync(laura, main, "Quinces")).Topic;

        (await _waivers.IsWaivedAsync(Conversation(frans), new Account(Home, Fran), default)).ShouldBeTrue();
        (await _waivers.IsWaivedAsync(Conversation(lauras), new Account(Home, Laura), default)).ShouldBeFalse();
    }

    private async Task<TopicMetadata> SharedTopicAsync(HubConnection owner, string name)
    {
        var topic = await StartTopicAsync(owner, name);
        await owner.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);
        return topic with { Shared = true };
    }

    private static Task<StartedSideChat> StartSideAsync(
        HubConnection by, TopicMetadata main, string name, string? id = null, IReadOnlyList<AttachmentReference>? files = null) =>
        by.InvokeAsync<StartedSideChat>(
            "StartSideChat", main.AgentId, main.TopicId, main.ChatId, id ?? ConversationIdGenerator.NewTopicId(), name, files);

    private static async Task<TopicMetadata> OpenSideAsync(HubConnection by, TopicMetadata main)
    {
        var side = (await StartSideAsync(by, main, "Aside")).Topic;
        (await by.InvokeAsync<bool>("StartSession", side.AgentId, side.TopicId, side.ChatId, side.ThreadId, side.Name)).ShouldBeTrue();
        return side;
    }

    private static async Task<IReadOnlyList<string>> SidesAsync(HubConnection by, TopicMetadata main) =>
        [.. (await by.InvokeAsync<TopicPage>("GetSideChats", main.AgentId, main.TopicId, main.ChatId)).Topics.Select(t => t.TopicId)];

    // The turn as the agent is handed it, over at once.
    private async Task<ChannelMessageNotification> SentAsync(
        HubConnection by, TopicMetadata topic, string words, IReadOnlyList<AttachmentReference>? files = null)
    {
        await ReceiveAsync();
        (await by.StreamAsync<SendReceipt>("SendTurn", new TurnRequest(topic.TopicId, Guid.NewGuid().ToString("N"), words, Attachments: files))
            .SingleAsync()).Refusal.ShouldBeNull();
        var turn = await SingleTurnAsync();
        _streams.CancelStream(topic.TopicId);
        return turn;
    }

    private static string Conversation(TopicMetadata topic) => new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId;

    private async Task<IReadOnlyList<ChatMessage>> LineAsync(TopicMetadata topic) =>
        await _store.GetMessagesAsync(new AgentKey(Conversation(topic), topic.AgentId).ToString()) ?? [];

    private Task SaysAsync(TopicMetadata topic, params (string Id, ChatRole Role, string Text)[] said) =>
        SaysAsync(topic, [.. said.Select(m => (m.Id, m.Role, m.Text, (SideChatNote?)null))]);

    private Task SaysAsync(TopicMetadata topic, params (string Id, ChatRole Role, string Text, SideChatNote? Told)[] said) =>
        _store.AppendMessagesAsync(new AgentKey(Conversation(topic), topic.AgentId).ToString(),
            [.. said.Select(m =>
            {
                var message = new ChatMessage(m.Role, m.Text);
                message.SetEntryId(m.Id);
                message.SetSideChat(m.Told);
                return message;
            })]);
}