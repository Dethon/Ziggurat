using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

// What the sidebar says under an empty row area, decided where it can be tested without
// rendering anything.
public class TopicListSelectorsTests
{
    private static readonly TopicsState _answered = TopicsState.Initial with { IsLoading = false };

    // A page just opened has not been answered: it has no list yet, which is not an empty one.
    [Fact]
    public void APageNotAnsweredYet_ShowsNoLabel()
    {
        TopicListSelectors.EmptyLabel(TopicsState.Initial).ShouldBeNull();
    }

    // Every keystroke wipes the list before the debounced fetch answers. That gap is not a
    // result, so it carries no caption at all.
    [Fact]
    public void AnEmptyListStillLoading_ShowsNoLabel()
    {
        var state = TopicsState.Initial with { IsLoading = true, SearchQuery = "abc" };

        TopicListSelectors.EmptyLabel(state).ShouldBeNull();
    }

    [Fact]
    public void AnEmptySearchAnswer_SaysNothingFound()
    {
        var state = _answered with { SearchQuery = "abc" };

        TopicListSelectors.EmptyLabel(state).ShouldBe("Nothing found");
    }

    [Fact]
    public void AnEmptyArchive_SaysNothingArchived()
    {
        var state = _answered with { ShowingArchived = true };

        TopicListSelectors.EmptyLabel(state).ShouldBe("Nothing archived");
    }

    [Fact]
    public void AnEmptyOrdinaryList_SaysNoConversationsYet()
    {
        TopicListSelectors.EmptyLabel(_answered).ShouldBe("No conversations yet");
    }

    // The new conversation's own row is in the list then, and "No conversations yet" under it
    // would say the row is not there.
    [Fact]
    public void AnEmptyOrdinaryListWithANewConversationOpen_ShowsNoLabel()
    {
        TopicListSelectors.EmptyLabel(_answered with { NewConversationOpen = true }).ShouldBeNull();
    }

    // What a search found, or the archive holds, is still said: the new conversation is neither.
    [Fact]
    public void AnEmptySearchOrArchiveWithANewConversationOpen_StillSaysSo()
    {
        var open = _answered with { NewConversationOpen = true };

        TopicListSelectors.EmptyLabel(open with { SearchQuery = "abc" }).ShouldBe("Nothing found");
        TopicListSelectors.EmptyLabel(open with { ShowingArchived = true }).ShouldBe("Nothing archived");
    }

    [Fact]
    public void ARowForTheSelectedAgent_NeedsNoLabel()
    {
        var state = TopicsState.Initial with
        {
            SelectedAgentId = "agent-1",
            Paging = TopicPaging.FirstPage([Row("agent-1")], null)
        };

        TopicListSelectors.EmptyLabel(state).ShouldBeNull();
    }

    // The row area filters to the selected agent, so a row held for another agent still leaves
    // it empty.
    [Fact]
    public void OnlyAnotherAgentsRows_StillLabelTheEmptyList()
    {
        var state = _answered with
        {
            SelectedAgentId = "agent-1",
            Paging = TopicPaging.FirstPage([Row("agent-2")], null)
        };

        TopicListSelectors.EmptyLabel(state).ShouldBe("No conversations yet");
    }

    private static StoredTopic Row(string agentId) => new()
    {
        TopicId = $"topic-of-{agentId}",
        AgentId = agentId,
        Name = "Topic",
        CreatedAt = new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc)
    };
}