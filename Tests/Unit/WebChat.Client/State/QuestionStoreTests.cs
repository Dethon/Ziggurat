using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.State;
using WebChat.Client.State.Question;

namespace Tests.Unit.WebChat.Client.State;

public sealed class QuestionStoreTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly QuestionStore _store;

    public QuestionStoreTests()
    {
        _store = new QuestionStore(_dispatcher);
    }

    public void Dispose() => _store.Dispose();

    private static QuestionAskedMessage Asked(string questionId, string? askedBy = null) =>
        new(questionId, $"About {questionId}?", ["Yes", "No"], askedBy);

    private IEnumerable<string> PendingIds => _store.State.Pending.Select(p => p.Asked.QuestionId);

    // The live stream and the wire a resume opens may both carry it.
    [Fact]
    public void ShowQuestion_TheSameQuestionArrivesTwice_IsPendingOnce()
    {
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("q1")));
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("q1")));

        PendingIds.ShouldBe(["q1"]);
    }

    // A model asks two things in one message: a single slot hid the first behind the second.
    [Fact]
    public void ShowQuestion_TwoInOneTopic_BothWait_OldestFirst()
    {
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("q1")));
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("q2")));

        PendingIds.ShouldBe(["q1", "q2"]);
    }

    [Fact]
    public void QuestionResolved_TakesOnlyItsOwnCardAway()
    {
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("q1")));
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("q2")));

        _dispatcher.Dispatch(new QuestionResolved("q1"));

        PendingIds.ShouldBe(["q2"]);
    }

    // What the hub still lists is the whole truth about one conversation's cards, and says nothing
    // about another's.
    [Fact]
    public void TopicQuestionsReconciled_DropsWhatTheHubNoLongerLists_AndAddsWhatThisPageNeverSaw()
    {
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("answered-while-away")));
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("still")));
        _dispatcher.Dispatch(new ShowQuestion("topic-2", Asked("elsewhere")));

        _dispatcher.Dispatch(new TopicQuestionsReconciled("topic-1", [Asked("still"), Asked("never-seen")]));

        PendingIds.ShouldBe(["still", "elsewhere", "never-seen"]);
    }

    [Fact]
    public void Cards_AreTheOpenTopicsAlone()
    {
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("q1")));
        _dispatcher.Dispatch(new ShowQuestion("topic-2", Asked("q2")));

        QuestionCard.In(_store.State, "topic-2", "fran").ShouldHaveSingleItem().Asked.QuestionId.ShouldBe("q2");
        QuestionCard.In(_store.State, null, "fran").ShouldBeEmpty();
    }

    // Its asker's to answer; anyone else reads it. One acting for nobody is left to the hub's rule.
    [Theory]
    [InlineData("fran", "fran", true)]
    [InlineData("fran", "laura", false)]
    [InlineData("fran", null, false)]
    [InlineData(null, "laura", true)]
    public void Cards_AreAnswerableByTheirAskerAlone(string? askedBy, string? viewer, bool answerable)
    {
        _dispatcher.Dispatch(new ShowQuestion("topic-1", Asked("q1", askedBy)));

        QuestionCard.In(_store.State, "topic-1", viewer).ShouldHaveSingleItem().Answerable.ShouldBe(answerable);
    }
}