using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Integration.StateManagers;

// A side chat is a topic kept under the one it was opened beside: no list, archive or search holds it, and its
// parent does.
public partial class RedisThreadStateStoreTests
{
    private static readonly DateTimeOffset _aside = new(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);

    private static TopicMetadata Side(string topicId, long chatId, string agentId, string of, DateTimeOffset? at = null) =>
        Topic(topicId, chatId, agentId, at ?? _aside) with { SideOf = new SideChatOf(of, "900:0", "a1") };

    [Fact]
    public async Task ASideChat_IsHeldByItsParentAlone()
    {
        var store = NewStore(new FakeTimeProvider(_aside));
        await store.SaveTopicAsync(Topic("t-main", 900, "agent-side", _aside));
        await store.SaveTopicAsync(Side("t-side", 901, "agent-side", of: "t-main"));

        // A reply lands in it, which is what puts an ordinary topic back in the list.
        await store.AppendMessagesAsync(HistoryKey("agent-side", 901), [new ChatMessage(ChatRole.Assistant, "four")]);

        (await ListedAsync(store, "agent-side")).ShouldBe(["t-main"]);
        (await store.GetRankedTopicPageAsync("agent-side", "default", _anyone, null, 10)).Topics
            .Select(t => t.TopicId).ShouldBe(["t-main"]);
        var side = (await store.GetSideChatsAsync("home", "agent-side", "t-main")).ShouldHaveSingleItem();
        (side.TopicId, side.MessageCount, side.LastMessageSnippet).ShouldBe(("t-side", 1, "four"));
        side.SideOf.ShouldBe(new SideChatOf("t-main", "900:0", "a1"));
    }

    [Fact]
    public async Task GetSideChatsAsync_IsTheParentsOwn_InTheOrderTheyWereOpened()
    {
        var store = NewStore(new FakeTimeProvider(_aside));
        await store.SaveTopicAsync(Side("t-later", 903, "agent-sides", of: "t-one", _aside.AddMinutes(5)));
        await store.SaveTopicAsync(Side("t-first", 902, "agent-sides", of: "t-one"));
        await store.SaveTopicAsync(Side("t-other", 904, "agent-sides", of: "t-two"));

        (await store.GetSideChatsAsync("home", "agent-sides", "t-one")).Select(t => t.TopicId).ShouldBe(["t-first", "t-later"]);
        (await store.GetSideChatsAsync("away", "agent-sides", "t-one")).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASideChat_Archived_IsInNoArchive()
    {
        var store = NewStore(new FakeTimeProvider(_aside));
        await store.SaveTopicAsync(Side("t-side-kept", 905, "agent-side-archive", of: "t-main"));

        await store.SetTopicArchivedAsync("home", "agent-side-archive", 905, "t-side-kept", archived: true);

        (await ListedAsync(store, "agent-side-archive", archived: true)).ShouldBeEmpty();
        (await store.GetSideChatsAsync("home", "agent-side-archive", "t-main")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task DeleteTopicAsync_TakesASideChatFromItsParent()
    {
        var store = NewStore(new FakeTimeProvider(_aside));
        await store.SaveTopicAsync(Side("t-side-gone", 906, "agent-side-delete", of: "t-main"));

        await store.DeleteTopicAsync("home", "agent-side-delete", 906, "t-side-gone");

        (await store.GetSideChatsAsync("home", "agent-side-delete", "t-main")).ShouldBeEmpty();
        (await redisFixture.Connection.GetDatabase().KeyExistsAsync(
            RedisThreadStateStore.SideChatsKey("home", "agent-side-delete", "t-main"))).ShouldBeFalse();
    }

    // The scripts put a record's wide ids back by the first name that looks like one.
    [Fact]
    public async Task ASideChat_WithWideIds_KeepsThemAndItsParents()
    {
        const long wide = 7_034_567_890_123_456_789;
        var of = new SideChatOf("t-wide-main", "8034567890123456789:4034567890123456789", null);
        var store = NewStore(new FakeTimeProvider(_aside));
        await store.SaveTopicAsync(Topic("t-wide", wide, "agent-side-wide", _aside) with { SideOf = of });

        await store.AppendMessagesAsync(HistoryKey("agent-side-wide", wide), [new ChatMessage(ChatRole.User, "one")]);
        await store.AppendMessagesAsync(HistoryKey("agent-side-wide", wide), [new ChatMessage(ChatRole.User, "two")]);

        var side = (await store.GetSideChatsAsync("home", "agent-side-wide", "t-wide-main")).ShouldHaveSingleItem();
        (side.ChatId, side.MessageCount, side.SideOf).ShouldBe((wide, 2, of));
    }

    // Everything the main chat held goes with it, and none of it counts as said in the side chat, which would be drawn
    // unread and kept as used.
    [Fact]
    public async Task BeginAsideAsync_CopiesTheMainChatsLine_ItsRunsAndItsSummary_AndShowsNoneOfIt()
    {
        var store = NewStore();
        var main = Conversation("agent-side-line", out _);
        var side = Conversation("agent-side-line", out var sideId);
        await store.AppendMessagesAsync(main.ToString(), ATurnThatRan("call-1"));
        await store.AppendMessagesAsync(new WorkerRunKey(main, "0a1b2c3d").ToString(), ARun("call-1"));
        await store.KeepAsync(main.ToString(), ConversationCompaction.AfterCall("call-1", "summary"), default);
        await store.SaveTopicAsync(Side("t-line", sideId, "agent-side-line", of: "t-main"));

        await store.BeginAsideAsync(main, side);

        var line = (await store.GetMessagesAsync(side.ToString())).ShouldNotBeNull();
        line.Select(m => m.Text).ShouldBe((await store.GetMessagesAsync(main.ToString()))!.Select(m => m.Text));
        line.ShouldAllBe(m => m.IsInherited());
        (await store.GetMessagesAsync(new WorkerRunKey(side, "0a1b2c3d").ToString())).ShouldNotBeNull().Length.ShouldBe(4);
        (await store.FindAsync(side.ToString(), default)).ShouldBe(ConversationCompaction.AfterCall("call-1", "summary"));
        (await store.GetHistoryAsync("agent-side-line", sideId, 0)).ShouldBeEmpty();
        var topic = (await store.GetTopicAsync("home", "agent-side-line", sideId, "t-line")).ShouldNotBeNull();
        (topic.MessageCount, topic.LastMessageSnippet).ShouldBe((0, null));

        await store.AppendMessagesAsync(side.ToString(), [new ChatMessage(ChatRole.User, "aside")]);

        (await store.GetHistoryAsync("agent-side-line", sideId, 0)).ShouldHaveSingleItem().Content.ShouldBe("aside");
        (await store.GetTopicAsync("home", "agent-side-line", sideId, "t-line")).ShouldNotBeNull().MessageCount.ShouldBe(1);
    }

    // A page that lost the answer asks for the same side chat again.
    [Fact]
    public async Task BeginAsideAsync_AskedAgain_CopiesNothingTwice()
    {
        var store = NewStore();
        var main = Conversation("agent-side-twice", out _);
        var side = Conversation("agent-side-twice", out _);
        await store.AppendMessagesAsync(main.ToString(), [new ChatMessage(ChatRole.User, "hola")]);

        await store.BeginAsideAsync(main, side);
        await store.AppendMessagesAsync(side.ToString(), [new ChatMessage(ChatRole.User, "aside")]);
        await store.BeginAsideAsync(main, side);

        (await store.GetMessagesAsync(side.ToString()))!.Select(m => m.Text).ShouldBe(["hola", "aside"]);
    }
}