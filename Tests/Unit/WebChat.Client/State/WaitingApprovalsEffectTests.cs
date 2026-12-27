using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.State;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;

namespace Tests.Unit.WebChat.Client.State;

// A question another channel asked is offered to the chat clients open at that moment, so one
// opened afterwards — from the push that told its person — asks the hub what it still offers.
public sealed class WaitingApprovalsEffectTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly ConnectionStore _connectionStore;
    private readonly ApprovalStore _approvalStore;
    private readonly FakeApprovalService _approvals = new();
    private readonly WaitingApprovalsEffect _effect;

    public WaitingApprovalsEffectTests()
    {
        _connectionStore = new ConnectionStore(_dispatcher);
        _approvalStore = new ApprovalStore(_dispatcher);
        _effect = new WaitingApprovalsEffect(
            _connectionStore, _approvalStore, _approvals, _dispatcher, new RecordingLogger<WaitingApprovalsEffect>());
    }

    public void Dispose()
    {
        _effect.Dispose();
        _approvalStore.Dispose();
        _connectionStore.Dispose();
    }

    [Fact]
    public async Task BecomingLive_TheFirstTimeAndAfterAnInterruption_ShowsWhatIsStillOffered()
    {
        _approvals.Offered.Add(new ToolApprovalRequestMessage("offer-1", [], "fran"));

        _dispatcher.Dispatch(new ConnectionConnected());

        await Eventually.Until(() => _approvalStore.State.CurrentRequest?.ApprovalId == "offer-1", "the offer to show");
        _approvalStore.State.TopicId.ShouldBeNull();

        _approvals.Offered.Clear();
        _approvals.Offered.Add(new ToolApprovalRequestMessage("offer-2", [], "fran"));
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        await Eventually.Until(() => _approvalStore.State.CurrentRequest?.ApprovalId == "offer-2", "the catch-up to replace it");
        _approvalStore.State.Pending.ShouldHaveSingleItem();
    }

    // Only the open topic is taken up again, so the cards of the others are asked about here: one settled meanwhile
    // told this page nothing, and nothing else takes it off the screen.
    [Fact]
    public async Task BecomingLiveAgain_TakesDownTheCardsSettledMeanwhile_WhicheverTopicTheyAreOf()
    {
        var waiting = new ToolApprovalRequestMessage("waiting", []);
        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ShowApproval("topic-1", new ToolApprovalRequestMessage("settled", [])));
        _dispatcher.Dispatch(new ShowApproval("topic-2", waiting));
        _dispatcher.Dispatch(new ShowApproval("topic-gone", new ToolApprovalRequestMessage("of-a-deleted-topic", [])));
        _approvals.SetPendingApproval("topic-2", waiting);
        _approvals.RefusedTopics.Add("topic-gone");

        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        await Eventually.Until(() => _approvalStore.State.Pending.Count == 1, "the settled cards to come down");
        _approvalStore.State.Pending.ShouldHaveSingleItem().Request.ShouldBe(waiting);
    }
}
