using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

public class TopicsStoreTests : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _store;

    public TopicsStoreTests()
    {
        _dispatcher = new Dispatcher();
        _store = new TopicsStore(_dispatcher);
    }

    public void Dispose() => _store.Dispose();

    // The list is held most recently written first, so a topic that has just been created leads
    // it rather than landing at the end.
    [Fact]
    public void AddTopic_PutsTheNewTopicAtTheTopOfTheList()
    {
        // Arrange
        var initialTopics = new List<StoredTopic> { CreateTopic("topic-1", "Topic One") };
        _dispatcher.Dispatch(new TopicsLoaded(initialTopics));

        // Act
        _dispatcher.Dispatch(new AddTopic(CreateTopic("topic-2", "Topic Two", writtenAt: DateTime.UtcNow.AddHours(1))));

        // Assert
        _store.State.Topics.Count.ShouldBe(2);
        _store.State.Topics[0].TopicId.ShouldBe("topic-2");
    }

    [Fact]
    public void UpdateTopic_ReplacesExistingTopic()
    {
        // Arrange
        var topics = new List<StoredTopic> { CreateTopic("topic-1", "Original Name") };
        _dispatcher.Dispatch(new TopicsLoaded(topics));

        // Act
        _dispatcher.Dispatch(new UpdateTopic(CreateTopic("topic-1", "Updated Name")));

        // Assert
        _store.State.Topics.Count.ShouldBe(1);
        _store.State.Topics[0].Name.ShouldBe("Updated Name");
    }

    [Fact]
    public void TopicRemoved_RemovesFromTopicsList()
    {
        // Arrange
        var topics = new List<StoredTopic>
        {
            CreateTopic("topic-1", "Topic One"),
            CreateTopic("topic-2", "Topic Two")
        };
        _dispatcher.Dispatch(new TopicsLoaded(topics));

        // Act
        _dispatcher.Dispatch(new TopicRemoved("topic-1"));

        // Assert
        _store.State.Topics.Count.ShouldBe(1);
        _store.State.Topics[0].TopicId.ShouldBe("topic-2");
    }

    [Fact]
    public void TopicRemoved_ClearsSelectionIfSelectedTopicRemoved()
    {
        // Arrange
        var topics = new List<StoredTopic> { CreateTopic("topic-1", "Topic One") };
        _dispatcher.Dispatch(new TopicsLoaded(topics));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        // Act
        _dispatcher.Dispatch(new TopicRemoved("topic-1"));

        // Assert
        _store.State.SelectedTopicId.ShouldBeNull();
        _store.State.SelectedTopic.ShouldBeNull();
    }

    [Fact]
    public void RemoveTopic_IsACommandAndLeavesTheListAlone()
    {
        // The row leaves the sidebar only on TopicRemoved, after the server confirmed
        // the delete — never optimistically on the RemoveTopic command itself.
        var topics = new List<StoredTopic> { CreateTopic("topic-1", "Topic One") };
        _dispatcher.Dispatch(new TopicsLoaded(topics));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        _dispatcher.Dispatch(new RemoveTopic("topic-1"));

        _store.State.Topics.Count.ShouldBe(1);
        _store.State.SelectedTopicId.ShouldBe("topic-1");
    }

    [Fact]
    public void SetAgents_WhenSelectedAgentRemoved_ClearsSelectedTopic()
    {
        _dispatcher.Dispatch(new SetAgents([new("a", "A", null), new("b", "B", null)]));
        _dispatcher.Dispatch(new SelectAgent("b"));
        _dispatcher.Dispatch(new TopicsLoaded([CreateTopic("topic-b", "Topic B", "b")]));
        _dispatcher.Dispatch(new SelectTopic("topic-b"));

        _dispatcher.Dispatch(new SetAgents([new("a", "A", null), new("c", "C", null)]));

        _store.State.SelectedAgentId.ShouldBe("a");
        _store.State.SelectedTopicId.ShouldBeNull();
    }

    // Marta's open Chef conversation closed under her when an owner removed Chef, and her next message
    // went to Jonas with nothing said: the page names the agent that went until she picks another.
    [Fact]
    public void SetAgents_WhenSelectedAgentRemoved_NamesItUntilAnotherIsPicked()
    {
        _dispatcher.Dispatch(new SetAgents([new("a", "Jonas", null), new("b", "Chef", null)]));
        _dispatcher.Dispatch(new SelectAgent("b"));

        _dispatcher.Dispatch(new SetAgents([new("a", "Jonas", null)]));
        _store.State.RemovedAgentName.ShouldBe("Chef");

        _dispatcher.Dispatch(new SetAgents([new("a", "Jonas", null)]));
        _store.State.RemovedAgentName.ShouldBe("Chef", "a later catalogue removes nothing more");

        _dispatcher.Dispatch(new SelectAgent("a"));
        _store.State.RemovedAgentName.ShouldBeNull();
    }

    [Fact]
    public void SetAgents_WhenSelectedAgentRemoved_IsForgottenOnceAConversationOpens()
    {
        _dispatcher.Dispatch(new SetAgents([new("a", "Jonas", null), new("b", "Chef", null)]));
        _dispatcher.Dispatch(new SelectAgent("b"));
        _dispatcher.Dispatch(new SetAgents([new("a", "Jonas", null)]));

        _dispatcher.Dispatch(new SelectTopic("topic-a"));

        _store.State.RemovedAgentName.ShouldBeNull();
    }

    [Fact]
    public void SetAgents_WhenSelectedAgentStillPresent_KeepsSelectedTopic()
    {
        _dispatcher.Dispatch(new SetAgents([new("a", "A", null), new("b", "B", null)]));
        _dispatcher.Dispatch(new SelectAgent("b"));
        _dispatcher.Dispatch(new TopicsLoaded([CreateTopic("topic-b", "Topic B", "b")]));
        _dispatcher.Dispatch(new SelectTopic("topic-b"));

        _dispatcher.Dispatch(new SetAgents([new("b", "B", null), new("c", "C", null)]));

        _store.State.SelectedTopicId.ShouldBe("topic-b");
    }

    [Fact]
    public void SetAgents_WhenSelectedAgentRemovedAndListEmpty_ClearsSelection()
    {
        _dispatcher.Dispatch(new SetAgents([new("a", "A", null)]));
        _dispatcher.Dispatch(new SelectAgent("a"));

        _dispatcher.Dispatch(new SetAgents([]));

        _store.State.SelectedAgentId.ShouldBeNull();
    }

    // The query and the toggle describe what was being read on the previous agent. Carried
    // across a switch they would caption the new agent's ordinary rows as a search or archive,
    // and drive the next scroll fetch against the wrong range.
    [Fact]
    public void SelectAgent_ResetsTheSearchAndTheArchiveToggle()
    {
        _dispatcher.Dispatch(new SearchTopics("abc"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));

        _dispatcher.Dispatch(new SelectAgent("agent-2"));

        _store.State.SearchQuery.ShouldBe("");
        _store.State.ShowingArchived.ShouldBeFalse();
    }

    // Falling back to another agent after a catalog refresh is a switch like any other.
    [Fact]
    public void SetAgents_WhenSelectedAgentRemoved_ResetsTheSearchAndTheArchiveToggle()
    {
        _dispatcher.Dispatch(new SetAgents([new("a", "A", null), new("b", "B", null)]));
        _dispatcher.Dispatch(new SelectAgent("b"));
        _dispatcher.Dispatch(new SearchTopics("abc"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));

        _dispatcher.Dispatch(new SetAgents([new("a", "A", null)]));

        _store.State.SearchQuery.ShouldBe("");
        _store.State.ShowingArchived.ShouldBeFalse();
    }

    // Catch-up collapses the list to its first page, but the conversation stays open. The model
    // picked up on selection is what still knows the agent, chat and thread the open session
    // needs once the row itself is gone.
    [Fact]
    public void SelectTopic_HoldsTheModelAfterItsRowLeavesTheList()
    {
        _dispatcher.Dispatch(new TopicsLoaded([CreateTopic("topic-1", "Deep One")]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        _dispatcher.Dispatch(new TopicsLoaded([CreateTopic("topic-2", "Top Of List")]));

        _store.State.SelectedTopic.ShouldNotBeNull();
        _store.State.SelectedTopic.TopicId.ShouldBe("topic-1");
        _store.State.SelectedTopic.ChatId.ShouldBe(123);
        _store.State.SelectedTopic.ThreadId.ShouldBe(456);
    }

    [Fact]
    public void SelectAgent_DropsTheHeldModelWithTheSelection()
    {
        _dispatcher.Dispatch(new TopicsLoaded([CreateTopic("topic-1", "Topic One")]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        _dispatcher.Dispatch(new SelectAgent("agent-2"));

        _store.State.SelectedTopic.ShouldBeNull();
    }

    // Its list has no row of the conversation left open, and what was typed next went into the other space.
    [Fact]
    public void SpaceValidated_ClosesTheOtherSpacesConversation_AndASpaceRejoinedKeepsItsOwn()
    {
        _dispatcher.Dispatch(new TopicsLoaded([CreateTopic("topic-1", "Topic One")]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        _dispatcher.Dispatch(new SpaceValidated("default", "Main", "#112233", Rejoined: true));
        _store.State.SelectedTopicId.ShouldBe("topic-1");

        _dispatcher.Dispatch(new SpaceValidated("kitchen", "Kitchen", "#112233"));
        _store.State.SelectedTopicId.ShouldBeNull();
        _store.State.SelectedTopic.ShouldBeNull();
    }

    [Fact]
    public void SpaceValidated_ClosesANewConversationNothingWasWrittenIn_UnlessThePageWasStillLoading()
    {
        _dispatcher.Dispatch(new CreateNewTopic());
        _dispatcher.Dispatch(new SpaceValidated("default", "Main", "#112233"));
        _store.State.NewConversationOpen.ShouldBeTrue();

        _dispatcher.Dispatch(new SelectAgent("agent-1", Picked: false));
        _dispatcher.Dispatch(new CreateNewTopic());
        _dispatcher.Dispatch(new SpaceValidated("kitchen", "Kitchen", "#112233"));
        _store.State.NewConversationOpen.ShouldBeFalse();
    }

    [Fact]
    public void MetadataRoundTrip_PreservesSpaceSlug()
    {
        var metadata = new TopicMetadata(
            "topic-1", 123L, 456L, "agent-1", "Test",
            DateTimeOffset.UtcNow, null, "my-space");

        var topic = StoredTopic.FromMetadata(metadata);

        topic.SpaceSlug.ShouldBe("my-space");
        topic.ToMetadata().SpaceSlug.ShouldBe("my-space");
    }

    // A conversation started by attaching a file is named after the file until its opening message
    // names it, which the row's marker says. News of the topic from the hub (its having been read,
    // which is told at once now) carries no marker, and replacing the row with it left the
    // conversation named after the file for good.
    [Fact]
    public void UpdateTopic_UnderTheSameName_KeepsTheMarkThatTheNameIsTheFiles()
    {
        var started = CreateTopic("topic-1", "photo.png");
        started.NameIsAStandIn = true;
        _dispatcher.Dispatch(new AddTopic(started));

        _dispatcher.Dispatch(new UpdateTopic(StoredTopic.FromMetadata(started.ToMetadata() with { ReadPosition = 0 })));
        _store.State.Topics.Single().NameIsAStandIn.ShouldBeTrue();

        _dispatcher.Dispatch(new UpdateTopic(StoredTopic.FromMetadata(started.ToMetadata() with { Name = "Renamed elsewhere" })));
        _store.State.Topics.Single().NameIsAStandIn.ShouldBeFalse();
    }

    // A new conversation is open from the moment it is asked for, before anything is written in it:
    // the open conversation is closed and the list is told to show the one not begun.
    [Fact]
    public void CreateNewTopic_OpensANewConversationInPlaceOfTheOneOpen()
    {
        _dispatcher.Dispatch(new TopicsLoaded([CreateTopic("topic-1", "Topic One")]));
        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        _dispatcher.Dispatch(new CreateNewTopic());

        _store.State.NewConversationOpen.ShouldBeTrue();
        _store.State.SelectedTopicId.ShouldBeNull();
        _store.State.SelectedTopic.ShouldBeNull();
    }

    // Nothing was written in it, so there is nothing to keep once another conversation is opened. A
    // first message opens the conversation it began the same way, which is what takes its place.
    [Fact]
    public void SelectTopic_ClosesANewConversationNothingWasWrittenIn()
    {
        _dispatcher.Dispatch(new TopicsLoaded([CreateTopic("topic-1", "Topic One")]));
        _dispatcher.Dispatch(new CreateNewTopic());

        _dispatcher.Dispatch(new SelectTopic("topic-1"));

        _store.State.NewConversationOpen.ShouldBeFalse();
    }

    // It was to be begun with the agent then shown.
    [Fact]
    public void SelectAgent_ClosesANewConversationNothingWasWrittenIn()
    {
        _dispatcher.Dispatch(new SetAgents([new("a", "A", null), new("b", "B", null)]));
        _dispatcher.Dispatch(new SelectAgent("a"));
        _dispatcher.Dispatch(new CreateNewTopic());

        _dispatcher.Dispatch(new SelectAgent("b"));

        _store.State.NewConversationOpen.ShouldBeFalse();
    }

    [Fact]
    public void SetAgents_WhenSelectedAgentRemoved_ClosesANewConversationNothingWasWrittenIn()
    {
        _dispatcher.Dispatch(new SetAgents([new("a", "A", null), new("b", "B", null)]));
        _dispatcher.Dispatch(new SelectAgent("b"));
        _dispatcher.Dispatch(new CreateNewTopic());

        _dispatcher.Dispatch(new SetAgents([new("a", "A", null)]));

        _store.State.NewConversationOpen.ShouldBeFalse();
    }

    // The list read again, a page of it, or news of another conversation is not the person leaving.
    [Fact]
    public void ANewConversation_StaysOpenWhileTheListChangesUnderIt()
    {
        _dispatcher.Dispatch(new CreateNewTopic());

        _dispatcher.Dispatch(new TopicsLoaded([CreateTopic("topic-1", "Topic One")]));
        _dispatcher.Dispatch(new AddTopic(CreateTopic("topic-2", "Topic Two")));
        _dispatcher.Dispatch(new TopicRemoved("topic-1"));
        _dispatcher.Dispatch(new SearchTopics("two"));

        _store.State.NewConversationOpen.ShouldBeTrue();
    }

    private static StoredTopic CreateTopic(
        string topicId, string name, string agentId = "agent-1", DateTime? writtenAt = null)
    {
        return new StoredTopic
        {
            TopicId = topicId,
            Name = name,
            AgentId = agentId,
            ChatId = 123,
            ThreadId = 456,
            CreatedAt = DateTime.UtcNow,
            LastMessageAt = writtenAt
        };
    }
}