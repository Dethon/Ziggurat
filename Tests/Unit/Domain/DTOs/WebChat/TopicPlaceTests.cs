using Domain.DTOs.WebChat;
using Shouldly;

namespace Tests.Unit.Domain.DTOs.WebChat;

public class TopicPlaceTests
{
    private static readonly DateTimeOffset _morning = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);

    private static TopicPlace Begun(string topicId, DateTimeOffset at) => new(TopicPlace.RankOf(at), topicId);

    // As a page and the store both do it: ranked where it was dropped, then the list read again.
    private static IReadOnlyList<TopicPlace> Move(IReadOnlyList<TopicPlace> list, string topicId, string? after)
    {
        var others = list.Where(p => p.TopicId != topicId).ToList();
        var rank = TopicPlace.RankStraightAfter(others, after).ShouldNotBeNull();
        return [.. others.Append(new TopicPlace(rank, topicId)).OrderByDescending(p => p)];
    }

    private static readonly IReadOnlyList<TopicPlace> _list =
    [
        Begun("c", _morning.AddMinutes(2)), Begun("b", _morning.AddMinutes(1)), Begun("a", _morning)
    ];

    private static string Ids(IEnumerable<TopicPlace> list) => string.Concat(list.Select(p => p.TopicId));

    [Fact]
    public void ATopicNobodyMoved_StandsByWhenItBegan_TheNewestFirst() =>
        Ids(_list.Reverse().OrderByDescending(p => p)).ShouldBe("cba");

    [Theory]
    [InlineData("a", null, "acb")]
    [InlineData("a", "c", "cab")]
    [InlineData("c", "a", "bac")]
    [InlineData("c", "b", "bca")]
    public void AMovedTopic_StandsStraightAfterTheOneNamed_OrAtTheHead(string moved, string? after, string order) =>
        Ids(Move(_list, moved, after)).ShouldBe(order);

    // A topic moved to the head is above every other there is, never above one still to come.
    [Fact]
    public void ANewTopic_StandsAboveOneMovedToTheHead()
    {
        var moved = Move(_list, "a", null);

        Ids(moved.Append(Begun("d", _morning.AddMinutes(3))).OrderByDescending(p => p)).ShouldBe("dacb");
    }

    // Two topics swapped over and over between the same two: there is always a rank left.
    [Fact]
    public void AGap_NeverRunsOut()
    {
        var list = _list.Append(Begun("d", _morning.AddMinutes(3))).OrderByDescending(p => p).ToList() as IReadOnlyList<TopicPlace>;

        foreach (var i in Enumerable.Range(0, 200))
        {
            var moved = i % 2 == 0 ? "b" : "c";
            list = Move(list, moved, "d");
            Ids(list).ShouldBe(i % 2 == 0 ? "dbca" : "dcba");
        }
    }

    // Nothing fits between two of one rank, so the moved one takes the place under both.
    [Fact]
    public void AfterOneOfTwoOfTheSameRank_StandsUnderBoth()
    {
        IReadOnlyList<TopicPlace> tied = [Begun("z", _morning), Begun("y", _morning), Begun("x", _morning.AddDays(-1)), Begun("w", _morning.AddDays(-2))];

        Ids(Move(tied, "w", "z")).ShouldBe("zywx");
    }

    [Fact]
    public void AfterATopicTheListDoesNotHold_IsNoRank() =>
        TopicPlace.RankStraightAfter(_list, "gone").ShouldBeNull();

    [Fact]
    public void APlace_IsReadBackAsItWasWritten_AndAnythingElseIsNone()
    {
        var place = Begun("a", _morning);

        TopicPlace.Parse(place.ToString()).ShouldBe(place);
        TopicPlace.Parse(null).ShouldBeNull();
        TopicPlace.Parse("garbage").ShouldBeNull();
    }
}