using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.State;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Question;

namespace Tests.Unit.WebChat.Client.State;

// A question asked while this page was away, in a topic it has not opened, told it nothing: becoming
// live it asks what still waits, which is what marks that topic's row.
public sealed class WaitingQuestionsEffectTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly ConnectionStore _connectionStore;
    private readonly QuestionStore _questions;
    private readonly FakeApprovalService _approvals = new();
    private readonly WaitingQuestionsEffect _effect;

    public WaitingQuestionsEffectTests()
    {
        _connectionStore = new ConnectionStore(_dispatcher);
        _questions = new QuestionStore(_dispatcher);
        _effect = new WaitingQuestionsEffect(
            _connectionStore, _approvals, _dispatcher, new RecordingLogger<WaitingQuestionsEffect>());
    }

    public void Dispose()
    {
        _effect.Dispose();
        _questions.Dispose();
        _connectionStore.Dispose();
    }

    [Fact]
    public async Task BecomingLive_TheFirstTimeAndAfterAnInterruption_HoldsExactlyWhatStillWaits()
    {
        _approvals.PendingQuestions["topic-1"] = [new QuestionAskedMessage("q1", "Which jam?")];

        _dispatcher.Dispatch(new ConnectionConnected());

        await Eventually.Until(() => _questions.State.Pending.Count == 1, "the waiting question to be held");
        _questions.State.Pending.ShouldHaveSingleItem().ShouldBe(new PendingQuestion("topic-1", _approvals.PendingQuestions["topic-1"][0]));

        _approvals.PendingQuestions.Clear();
        _approvals.PendingQuestions["topic-2"] = [new QuestionAskedMessage("q2", "Which bread?")];
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        await Eventually.Until(() => _questions.State.Pending.Any(p => p.TopicId == "topic-2"), "the catch-up to replace it");
        _questions.State.Pending.ShouldHaveSingleItem().Asked.QuestionId.ShouldBe("q2");
    }

    // A hub older than this page has no such read: it has said nothing, and what the page holds stays.
    [Fact]
    public async Task AHubThatRefusesTheRead_LeavesWhatThePageHolds()
    {
        _dispatcher.Dispatch(new ShowQuestion("topic-1", new QuestionAskedMessage("q1", "Which jam?")));
        _approvals.RefusesQuestionReads = true;

        _dispatcher.Dispatch(new ConnectionConnected());

        await Eventually.Settle();
        _questions.State.Pending.ShouldHaveSingleItem();
    }
}