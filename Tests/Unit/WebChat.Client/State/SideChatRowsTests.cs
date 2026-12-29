using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

public sealed class SideChatRowsTests
{
    [Fact]
    public void ARow_SaysWhatHappenedInASideChatNobodyIsLookingAt()
    {
        var answered = Side("answered");
        answered.MessageCount = 3;
        answered.ReadPosition = 1;
        var state = With(answered, Side("running"), Side("asking"));

        var rows = SideChatRow.Of(state, new HashSet<string> { "running" }, new HashSet<string> { "asking" });

        rows.Select(r => (r.Topic.TopicId, r.Unread, r.Running, r.Asking, r.Open)).ShouldBe(
        [
            ("answered", 2, false, false, false),
            ("running", 0, true, false, false),
            ("asking", 0, false, true, false)
        ], ignoreOrder: true);
    }

    // It is read and answered where it stands.
    [Fact]
    public void TheOneOnScreen_WaitsForNobody()
    {
        var side = Side("side");
        side.MessageCount = 3;
        var state = With(side) with { OpenedBeside = new Dictionary<string, string> { ["main"] = "side" } };

        var row = SideChatRow.Of(state, new HashSet<string>(), new HashSet<string> { "side" }).ShouldHaveSingleItem();

        (row.Unread, row.Asking, row.Open).ShouldBe((0, false, true));
    }

    private static StoredTopic Side(string topicId) => StoredTopic.FromMetadata(TestChat.SideChat(topicId, "main"));

    private static TopicsState With(params IReadOnlyList<StoredTopic> sides) =>
        TopicsState.Initial with
        {
            SelectedTopicId = "main",
            SideChats = new Dictionary<string, IReadOnlyList<StoredTopic>> { ["main"] = sides }
        };
}