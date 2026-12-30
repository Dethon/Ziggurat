using Domain.Channels;
using Domain.DTOs.Channel;

namespace Mcp.Hosting;

// The one way a channel server puts an item on the wire. Emitting answers "was anyone listening?"
// as its return value, with the freshness check inside the operation, so a caller can neither skip
// the question nor ask it a different way — which is how the same stale-subscriber defect landed
// independently in six hand-copied emitters.
//
// Sealed on purpose: substituting it in a test replaces the delivery path with an override of it.
// Tests construct a real ChannelInbox and drain it instead.
public sealed class ChannelNotificationEmitter
{
    private readonly ChannelInbox _inbox;
    private readonly DeliveryPolicy _policy;
    private readonly string? _subscriberId;

    public ChannelNotificationEmitter(ChannelInbox inbox, DeliveryPolicy policy, string? subscriberId = null)
    {
        ArgumentNullException.ThrowIfNull(inbox);
        DeliveryPolicyRules.ValidateSubscriberId(policy, subscriberId);
        _inbox = inbox;
        _policy = policy;
        _subscriberId = subscriberId;
    }

    public DeliveryPolicy Policy => _policy;

    // An agent polls that was not there before: gone until now, or begun again and holding nothing of what it was
    // told in memory alone. What is emitted meanwhile reaches it with this very poll. Told by its process's name, the
    // same on every poll it makes: another name is another process, and the last one's turns are gone with it.
    public event Action<string?> AgentArrived
    {
        add => _inbox.PollerArrived += value;
        remove => _inbox.PollerArrived -= value;
    }

    // The messages no agent has taken yet.
    public IEnumerable<ChannelMessageNotification> Waiting() =>
        _inbox.Waiting().Select(item => item.Message).OfType<ChannelMessageNotification>();

    // The token is honoured, not decorative: the callers that pass a real one settle a durable
    // record on the answer — a schedule is deleted or stamped, a routing entry removed, a broker
    // message completed. Delivering on the way down and reporting live would settle those records
    // for an item that reached nobody, so a cancelled emit delivers nothing and throws.
    public Task<bool> EmitAsync(ChannelMessageNotification payload, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Deliver(ChannelInboxItem.ForMessage(payload)));
    }

    // Whatever the policy, to nobody but a subscriber live as it lands: for a caller that puts the message
    // somewhere else on a no, where one left in a quiet subscriber's buffer would run after all. Not a
    // task, so a caller may hold a lock over it.
    public bool EmitIfLive(ChannelMessageNotification payload) => _inbox.EnqueueIfLive(ChannelInboxItem.ForMessage(payload));

    // The broadcast emit with both of its answers, for a caller answering an outside party — the
    // watch callback telling Home Assistant whether a fire was taken. Accepted means a registered
    // subscriber holds a copy, even a quiet one mid-reconnect; only "nobody registered at all" is a
    // loss. Defined for Broadcast alone: the other two policies never buffer for a quiet subscriber,
    // so their accepted and live answers are one answer.
    public Task<EnqueueReceipt> EmitWithReceiptAsync(ChannelMessageNotification payload, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_policy != DeliveryPolicy.Broadcast)
        {
            throw new InvalidOperationException(
                "EmitWithReceiptAsync is defined for the Broadcast policy: the other policies buffer nothing a live answer would not say.");
        }

        return Task.FromResult(_inbox.EnqueueWithReceipt(ChannelInboxItem.ForMessage(payload)));
    }

    public Task<bool> EmitCancelAsync(ChannelCancelNotification payload, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Deliver(ChannelInboxItem.ForCancel(payload)));
    }

    // An insistent alert for the agent to ring on its person's channels, and its stop. Liveness is
    // the answer here too: an alert nobody took rings nowhere, and its caller says so.
    public Task<bool> EmitAlertAsync(ChannelAlertNotification payload, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Deliver(ChannelInboxItem.ForAlert(payload)));
    }

    public Task<bool> EmitAlertStoppedAsync(ChannelAlertStoppedNotification payload, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Deliver(ChannelInboxItem.ForAlertStopped(payload)));
    }

    // One call per policy, and each of them answers liveness about the item it just took: a check
    // this method made first would be about a moment that has passed by the time the item lands, and
    // the callers that settle a durable record on the answer would settle it for an item that
    // reached nobody. Which subscribers an item goes to is the policy's difference; who was
    // listening is never a second question.
    private bool Deliver(ChannelInboxItem item) => _policy switch
    {
        DeliveryPolicy.BufferAlways => _inbox.EnqueueFor(_subscriberId!, item),
        DeliveryPolicy.GateOnLive => _inbox.EnqueueIfLive(item),
        _ => _inbox.Enqueue(item)
    };
}