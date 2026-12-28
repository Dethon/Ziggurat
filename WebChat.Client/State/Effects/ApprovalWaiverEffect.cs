using System.Collections.Concurrent;
using System.Reactive.Disposables;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Helpers;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// Whether the person waived the shown conversation's approvals: asked of the hub as it is opened and as the page
// comes back live on it, told by the hub in between, and set from the menu. Drawn as set before the hub answers;
// what the hub did not take is undone and said, so a switch shown on is one the agent goes by.
public sealed class ApprovalWaiverEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topics;
    private readonly ApprovalWaiverStore _waivers;
    private readonly IApprovalService _approvals;
    private readonly ILogger<ApprovalWaiverEffect> _logger;
    private readonly IDisposable _registrations;

    // How often each conversation's was set or told since the page opened: an answer asked for before the last
    // of them says what was, and would turn back the switch just pressed.
    private readonly ConcurrentDictionary<string, int> _changes = new();

    public ApprovalWaiverEffect(
        Dispatcher dispatcher, TopicsStore topics, ConnectionStore connection, ApprovalWaiverStore waivers,
        IApprovalService approvals, ILogger<ApprovalWaiverEffect> logger)
    {
        _dispatcher = dispatcher;
        _topics = topics;
        _waivers = waivers;
        _approvals = approvals;
        _logger = logger;
        _registrations = new CompositeDisposable(
            ShownTopicCatchUp.Subscribe(
                dispatcher, topics, connection, (topicId, moment) => ReadAsync(topicId).LogFaults(logger, moment)),
            dispatcher.RegisterHandler<ApprovalsWaived>(said => Changed(said.TopicId)),
            dispatcher.RegisterHandler<WaiveApprovals>(set =>
            {
                if (set.TopicId is { } topicId)
                {
                    SetAsync(topicId, set.Waived).LogFaults(logger, nameof(WaiveApprovals));
                }
            }));
    }

    private int Changed(string topicId) => _changes.AddOrUpdate(topicId, 1, (_, changes) => changes + 1);

    // Quiet when it cannot be asked, and when the hub will not say (one from before waivers, or a conversation no
    // longer this person's to see): the next moment asks again.
    private async Task ReadAsync(string topicId)
    {
        if (_topics.State.Find(topicId) is not { } topic)
        {
            return;
        }

        var asked = _changes.GetValueOrDefault(topicId);
        try
        {
            if (await _approvals.GetApprovalsWaivedAsync(topic.AgentId, topic.ChatId, topicId) is { IsLive: true } answered
                && _changes.GetValueOrDefault(topicId) == asked)
            {
                _dispatcher.Dispatch(new ApprovalsWaived(topicId, answered.Value));
            }
        }
        catch (HubException refused)
        {
            _logger.LogInformation("Whether topic {TopicId} asks for approvals not read: {Reason}", topicId, refused.Message);
        }
    }

    private async Task SetAsync(string topicId, bool waived)
    {
        var change = Changed(topicId);
        if (_topics.State.Find(topicId) is not { } topic)
        {
            return;
        }

        try
        {
            if (!(await _approvals.SetApprovalsWaivedAsync(topic.AgentId, topic.ChatId, topicId, waived)).IsLive)
            {
                Undo(topicId, waived, change, NotLiveToast.Message);
            }
        }
        catch (HubException refused)
        {
            Undo(topicId, waived, change, HubRefusal.MessageOf(refused));
        }
    }

    private void Undo(string topicId, bool waived, int change, string why)
    {
        if (_changes.GetValueOrDefault(topicId) == change && _waivers.State.Of(topicId) == waived)
        {
            _dispatcher.Dispatch(new ApprovalsWaived(topicId, !waived));
        }

        _dispatcher.Dispatch(new ShowError(why));
    }

    public void Dispose() => _registrations.Dispose();
}