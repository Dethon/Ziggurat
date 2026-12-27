using System.Reactive.Linq;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Connection;

namespace WebChat.Client.State.Effects;

// An approval is told to the pages open as it is asked, and so is its answer. Every time it becomes live, the first
// time too, a page asks the hub what it still offers its person — one opened from the push that told them, say, was
// told nothing — and what still waits in each topic it shows a card of: only the open topic, and those with a reply
// running, are taken up again.
public sealed class WaitingApprovalsEffect : IDisposable
{
    private readonly IApprovalService _approvalService;
    private readonly Dispatcher _dispatcher;
    private readonly IDisposable _subscription;

    public WaitingApprovalsEffect(
        ConnectionStore connectionStore,
        ApprovalStore approvalStore,
        IApprovalService approvalService,
        Dispatcher dispatcher,
        ILogger<WaitingApprovalsEffect> logger)
    {
        _approvalService = approvalService;
        _dispatcher = dispatcher;
        _subscription = connectionStore.StateObservable
            .Where(state => state.Status == ConnectionStatus.Connected)
            .Select(state => state.Epoch)
            .DistinctUntilChanged()
            .Subscribe(_ =>
            {
                CatchUpOffersAsync().LogFaults(logger, "offered approvals");
                approvalStore.State.Pending.Select(card => card.TopicId).OfType<string>().Distinct().ToList()
                    .ForEach(topicId => CatchUpAsync(topicId).LogFaults(logger, "a topic's approvals"));
            });
    }

    private async Task CatchUpOffersAsync()
    {
        var offered = await _approvalService.GetOfferedApprovalsAsync();
        if (offered.IsLive)
        {
            _dispatcher.Dispatch(new OfferedApprovalsReconciled(offered.Value ?? []));
        }
    }

    private async Task CatchUpAsync(string topicId)
    {
        try
        {
            var waiting = await _approvalService.GetPendingApprovalsForTopicAsync(topicId);
            if (waiting.IsLive)
            {
                _dispatcher.Dispatch(new TopicApprovalsReconciled(topicId, waiting.Value ?? []));
            }
        }
        catch (HubException refused) when (refused.Message.Contains(TopicRefusals.NoSuchConversation, StringComparison.Ordinal))
        {
            // Deleted meanwhile, or no longer this person's to see: nothing in it is theirs to answer.
            _dispatcher.Dispatch(new TopicApprovalsReconciled(topicId, []));
        }
    }

    public void Dispose() => _subscription.Dispose();
}