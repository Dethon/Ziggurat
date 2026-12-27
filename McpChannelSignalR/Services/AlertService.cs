using System.Collections.Concurrent;
using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

// An alert ringing for one person, shown on every chat client they have open wherever they are —
// the account:{userId} group each connection joins as it arrives, whatever space — and pushed to
// their devices, since an alarm has to reach a phone in a pocket and a client in the background
// sounds nothing. Theirs alone to dismiss, from any of their clients; the dismissal is the offer's
// answer, and every client showing it is told it ended. An alert that ended elsewhere (dismissed on
// Telegram, by another of its people or at a satellite, ./dismiss, rung out) is taken down the same way.
public sealed class AlertService(
    IHubNotificationSender hub,
    IPushNotificationService push,
    TimeProvider time,
    ILogger<AlertService> logger)
{
    // By whom it rings for too: one alert rings under one id for each of its people.
    private readonly ConcurrentDictionary<(string AlertId, Account Owner), Ringing> _ringing = new();

    public async Task<string> OfferAlertAsync(OfferAlertParams p, CancellationToken ct)
    {
        var offered = KeyValuePair.Create((p.AlertId, p.Owner), new Ringing(p.Text, p.Kind));
        // Offered again while it rings, by an agent that began again: nobody waits on the earlier offer.
        if (_ringing.TryGetValue(offered.Key, out var earlier))
        {
            earlier.Answer.TrySetResult(false);
        }

        _ringing[offered.Key] = offered.Value;
        await hub.SendToGroupAsync(
            TopicAudience.Account(p.Owner.UserId), "OnAlertOffered",
            new AlertOfferedNotification(p.AlertId, p.Text, p.Kind), CancellationToken.None);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var telling = TellPhonesAsync(p, over.Token);

        try
        {
            return await offered.Value.Answer.Task.WaitAsync(ct)
                ? ChannelProtocol.AlertDismissed
                : ChannelProtocol.NoAnswer;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await EndAsync(offered, dismissed: false);
            throw;
        }
        finally
        {
            await over.CancelAsync();
            await telling;
        }
    }

    // True when it was this person's to dismiss and still ringing; anyone else answers nothing, and
    // it keeps ringing for its owner.
    public async Task<bool> DismissAsync(string alertId, Account dismisser) =>
        _ringing.TryGetValue((alertId, dismisser), out var ringing)
        && await EndAsync(KeyValuePair.Create((alertId, dismisser), ringing), dismissed: true, answer: true);

    public Task SettleAlertAsync(string alertId, bool dismissed) =>
        Task.WhenAll(_ringing
            .Where(entry => entry.Key.AlertId == alertId)
            .Select(entry => EndAsync(entry, dismissed)));

    // What still rings for one person, for a chat client catching up on what it missed while it was
    // not open — the client the push brought up, above all.
    public IReadOnlyList<AlertOfferedNotification> OfferedTo(Account person) =>
        [.. _ringing
            .Where(entry => entry.Key.Owner == person)
            .Select(entry => new AlertOfferedNotification(entry.Key.AlertId, entry.Value.Text, entry.Value.Kind))];

    private async Task<bool> EndAsync(
        KeyValuePair<(string AlertId, Account Owner), Ringing> ended, bool dismissed, bool answer = false)
    {
        if (!_ringing.TryRemove(ended))
        {
            return false;
        }

        var (alertId, owner) = ended.Key;
        ended.Value.Answer.TrySetResult(answer);
        try
        {
            await hub.SendToGroupAsync(
                TopicAudience.Account(owner.UserId), "OnAlertSettled",
                new AlertSettledNotification(alertId, dismissed), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Taking alert {AlertId} off its owner's chat clients failed", alertId);
        }

        return true;
    }

    // Until it is over: beside the wait for its answer, which no push service holds up.
    private async Task TellPhonesAsync(OfferAlertParams p, CancellationToken ringing)
    {
        try
        {
            await foreach (var heldFor in AlertReminders.While(p.RingsFor, time, ringing))
            {
                await PushAsync(p, heldFor, ringing);
            }
        }
        catch (OperationCanceledException) when (ringing.IsCancellationRequested)
        {
        }
    }

    private async Task PushAsync(OfferAlertParams p, TimeSpan heldFor, CancellationToken ringing)
    {
        try
        {
            await push.SendToEveryPhoneAsync(p.Owner, new PushNotice(
                p.Kind == AnnounceKind.Alarm ? "Alarm" : "Timer", p.Text, "/", HeldFor: heldFor, AlertId: p.AlertId), ringing);
        }
        catch (Exception ex) when (!ringing.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to push alert {AlertId} to its owner's devices", p.AlertId);
        }
    }

    private sealed class Ringing(string text, AnnounceKind kind)
    {
        public string Text => text;
        public AnnounceKind Kind => kind;
        public TaskCompletionSource<bool> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}