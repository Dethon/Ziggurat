using Domain.DTOs.Channel;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.State;

// The app loaded again in the same window — back from a login page the agent sent, back from the
// account page, reloaded — opens the conversation it had open. An installed app has no address bar
// to say which, and landing on the list left the person to find where the agent's reply was arriving.
public sealed class OpenTopicEffectTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topics;
    private readonly SpaceStore _space;
    private readonly MessagesStore _messages;
    private readonly FakeOpenTopicMemory _memory = new();
    private readonly FakeLaunchLink _launch = new();
    private readonly OpenTopicEffect _effect;

    public OpenTopicEffectTests()
    {
        _topics = new TopicsStore(_dispatcher);
        _space = new SpaceStore(_dispatcher);
        _messages = new MessagesStore(_dispatcher);
        _effect = new OpenTopicEffect(_dispatcher, _topics, _messages, _space, _memory, _launch,
            new OpenConversation(_dispatcher, _topics, _space), new RecordingLogger<OpenTopicEffect>());
    }

    [Fact]
    public async Task OpeningAConversation_IsRememberedForThisSpace_AndANewChatForgetsIt()
    {
        _dispatcher.Dispatch(new SelectTopic("topic-2"));
        await TestChat.Eventually(() => _memory.Remembered.GetValueOrDefault("default") == "topic-2");

        _dispatcher.Dispatch(new SelectTopic(null));
        await TestChat.Eventually(() => !_memory.Remembered.ContainsKey("default"));
    }

    // "+" is how a new chat is asked for: reloaded after it, the window opened the conversation
    // the person had just left.
    [Fact]
    public async Task ANewConversationAskedFor_ForgetsTheOneRemembered()
    {
        _dispatcher.Dispatch(new SelectTopic("topic-2"));
        await TestChat.Eventually(() => _memory.Remembered.GetValueOrDefault("default") == "topic-2");

        _dispatcher.Dispatch(new CreateNewTopic());

        await TestChat.Eventually(() => !_memory.Remembered.ContainsKey("default"));
    }

    // Left by any other way, the window opened it again on the next load: the person had gone on from it.
    [Fact]
    public async Task AnotherAgentChosen_ForgetsTheConversationLeft()
    {
        _dispatcher.Dispatch(new SetAgents([Agent("agent-1"), Agent("agent-2")]));
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new SelectTopic("topic-2"));
        await TestChat.Eventually(() => _memory.Remembered.GetValueOrDefault("default") == "topic-2");

        _dispatcher.Dispatch(new SelectAgent("agent-2"));

        await TestChat.Eventually(() => !_memory.Remembered.ContainsKey("default"));
    }

    // Asked for before the hub's first list, it is the last thing the person asked: the list
    // arriving takes them neither to the conversation an address names nor to the one remembered.
    [Fact]
    public async Task ANewConversationOpenBeforeTheFirstList_IsNotLeftForAnother()
    {
        _launch.Topic = new LaunchTopic("agent-1", "topic-1");
        _dispatcher.Dispatch(new CreateNewTopic());

        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1"), Topic("topic-2")]));
        await Tests.Eventually.Settle();

        _topics.State.SelectedTopicId.ShouldBeNull();
        _topics.State.NewConversationOpen.ShouldBeTrue();
    }

    [Fact]
    public async Task TheFirstTopicsLoaded_ReopenTheConversationThisWindowHadOpen()
    {
        _memory.Remembered["default"] = "topic-2";

        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1"), Topic("topic-2")]));

        await TestChat.Eventually(() => _topics.State.SelectedTopicId == "topic-2");
    }

    [Fact]
    public async Task AConversationNoLongerListed_OpensNothing()
    {
        _memory.Remembered["default"] = "topic-gone";

        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1")]));
        await Tests.Eventually.Settle();

        _topics.State.SelectedTopicId.ShouldBeNull();
    }

    // The conversation the last visit left open is drawn before the hub is asked anything, so nothing
    // has opened it: the first list the hub answers does, which starts its session and reads it again.
    [Fact]
    public async Task AConversationDrawnFromTheLastVisit_IsOpenedByTheFirstListTheHubAnswers()
    {
        _dispatcher.Dispatch(LastVisits.Restored(openTopicId: "topic-2", "topic-1", "topic-2"));
        _topics.State.SelectionRestored.ShouldBeTrue();
        var opened = new List<string?>();
        using var _ = _dispatcher.RegisterHandler<SelectTopic>(action => opened.Add(action.TopicId));

        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1"), Topic("topic-2")]));

        await Tests.Eventually.Until(() => opened.Count > 0, "the restored conversation to be opened");
        opened.ShouldBe(["topic-2"]);
        _topics.State.SelectionRestored.ShouldBeFalse();
    }

    // The hub's first page is not every conversation: one the person left open, or tapped on the
    // device's list before the hub answered, may be on a later page. It is opened all the same, and it
    // is the hub refusing it that says it is gone (TopicSelectionEffect).
    [Fact]
    public async Task AConversationDrawnFromTheLastVisit_ThatTheFirstPageDoesNotHold_IsStillOpened()
    {
        _dispatcher.Dispatch(LastVisits.Restored(openTopicId: "topic-2", "topic-1", "topic-2"));
        var opened = new List<string?>();
        using var _ = _dispatcher.RegisterHandler<SelectTopic>(action => opened.Add(action.TopicId));

        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1")]));

        await Tests.Eventually.Until(() => opened.Count > 0, "the restored conversation to be opened");
        opened.ShouldBe(["topic-2"]);
        _messages.State.RestoredTopics.ShouldContain("topic-2");
    }

    // Only the load that opens the app: a later reload of the list (a reconnect, an archive toggle)
    // never takes the person somewhere they did not ask to go.
    [Fact]
    public async Task ALaterLoad_LeavesTheConversationOnScreenAlone()
    {
        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1"), Topic("topic-2")]));
        await Tests.Eventually.Settle();
        _memory.Remembered["default"] = "topic-2";

        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1"), Topic("topic-2")]));
        await Tests.Eventually.Settle();

        _topics.State.SelectedTopicId.ShouldBeNull();
    }

    // A notification's tap names the conversation its reply finished in, and that is what the person
    // asked to see — not the one this window had open before.
    [Fact]
    public async Task TheFirstTopicsLoaded_OpenTheConversationTheAddressNames_OverTheRememberedOne()
    {
        _memory.Remembered["default"] = "topic-2";
        _launch.Topic = new LaunchTopic("agent-1", "topic-1");

        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1"), Topic("topic-2")]));

        await TestChat.Eventually(() => _topics.State.SelectedTopicId == "topic-1");
        _launch.Spent.ShouldBe(1);
    }

    // A reply given in a side chat names both: the side chat is opened with the conversation it is beside.
    [Fact]
    public async Task AnAddressNamingASideChat_OpensItsConversationWithIt()
    {
        _launch.Topic = new LaunchTopic("agent-1", "topic-1", "side-1");
        SelectTopic? opened = null;
        using var _ = _dispatcher.RegisterHandler<SelectTopic>(action => opened = action);

        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1")]));

        await Tests.Eventually.Until(() => opened is not null, "the conversation the address names to be opened");
        opened.ShouldBe(new SelectTopic("topic-1", SideChatId: "side-1"));
    }

    // A conversation the list does not hold (archived, past the first page, left out by the list's
    // filter) opens nothing — not the remembered one, which is not what the tap was about. The app
    // lands on the space's list.
    [Fact]
    public async Task AnAddressNamingAConversationNotListed_OpensNothing()
    {
        _memory.Remembered["default"] = "topic-2";
        _launch.Topic = new LaunchTopic("agent-1", "topic-gone");

        _dispatcher.Dispatch(new TopicsLoaded([Topic("topic-1"), Topic("topic-2")]));
        await Tests.Eventually.Settle();

        _topics.State.SelectedTopicId.ShouldBeNull();
        _launch.Spent.ShouldBe(1);
    }

    private static AgentCatalogEntry Agent(string id) => new(id, id, null);

    private static StoredTopic Topic(string id) => StoredTopic.FromMetadata(TestChat.Topic(id));

    public void Dispose() => _effect.Dispose();
}