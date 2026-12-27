using Domain.Contracts;
using Domain.DTOs.Channel;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// An insistent alert for its people — one no satellite can ring, can say the words of, or was stopped on —
// rung wherever they are. A server raises it (the timers server has no channel of its own and holds no
// credential), and the agent, the one party holding every channel, offers it to each of them on each other
// channel that can show one: their chat clients with their push, their Telegram private chats. The first
// dismissal, any one's, ends it everywhere, as an approval's first answer does (ApprovalRelay): every
// channel, the one that raised it included, is settled and its offers called off.
//
// It ends three other ways: it is stopped by the server that raised it (./dismiss) or at a satellite
// ringing it too, before the channels' turn came or after, and every channel still showing it stops; nothing
// could show it, and the server is told at once rather than holding it as ringing; or nobody dismissed it for
// as long as it rings, and it rings out everywhere. No turn is run and no model is asked.
//
// The connections are watched rather than read once: a household's own channel server's connection
// appears when its tunnel first opens, and what it raises is heard from then on.
public sealed class AlertRelay(
    IConnectionSet<IAlertChannel> channels, IRingingAlerts ringing, ILogger<AlertRelay> logger, TimeProvider time)
{
    public async Task RunAsync(CancellationToken ct)
    {
        var listening = new List<Task>();
        try
        {
            await foreach (var origin in channels.WatchAsync(ct))
            {
                listening.Add(ListenAsync(origin, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        await Task.WhenAll(listening);
    }

    private async Task ListenAsync(IAlertChannel origin, CancellationToken ct)
    {
        try
        {
            await foreach (var signal in origin.Alerts.WithCancellation(ct))
            {
                switch (signal)
                {
                    case AlertSignal.Ring ring:
                        _ = RingAsync(origin, ring.Alert, ct);
                        break;
                    case AlertSignal.Stop stop:
                        await ringing.StopAsync(stop.AlertId);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task RingAsync(IAlertChannel origin, ChannelAlertNotification alert, CancellationToken ct)
    {
        if (ringing.Begin(alert.AlertId) is not { } stopped)
        {
            return;
        }

        try
        {
            using var offering = CancellationTokenSource.CreateLinkedTokenSource(ct, stopped);
            var dismissed = await DismissedOnAChannelAsync(origin, alert, offering.Token) || stopped.IsCancellationRequested;
            if (ct.IsCancellationRequested)
            {
                return;
            }

            // Settled before being called off, so a channel still showing it says it was dismissed
            // or rang out rather than only taking it down. The one it was dismissed on too, which may show it to
            // another of its people, and the origin, which knows it already only when it did the stopping.
            await Task.WhenAll(Reached(origin, alert).Select(channel => SettleAsync(channel, alert.AlertId, dismissed)));
            await offering.CancelAsync();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Alert {AlertId} could not be rung", alert.AlertId);
        }
        finally
        {
            ringing.End(alert.AlertId);
        }
    }

    // False when it ended any other way than by one of its people dismissing it on a channel: stopped by the
    // server that raised it or on a satellite, rung out, shown nowhere, or the agent stopping.
    private async Task<bool> DismissedOnAChannelAsync(
        IAlertChannel origin, ChannelAlertNotification alert, CancellationToken offering)
    {
        try
        {
            await Task.Delay(LeftUntil(alert.ChannelsFrom), time, offering);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        var left = LeftUntil(alert.EndsAt);
        if (left == TimeSpan.Zero)
        {
            return false;
        }

        var waiting = Reached(origin, alert)
            .Where(channel => channel != origin)
            .SelectMany(channel => alert.People.Select(person => (Channel: channel, Task: channel.OfferAlertAsync(
                new OfferAlertParams
                {
                    AlertId = alert.AlertId,
                    Owner = person,
                    Text = alert.Text,
                    Kind = alert.Kind,
                    AgentId = alert.AgentId,
                    RingsFor = left
                }, offering))))
            .ToList();
        var over = Task.Delay(left, time, offering);

        while (waiting.Count > 0)
        {
            var done = await Task.WhenAny(waiting.Select(w => w.Task).Append(over));
            if (done == over)
            {
                return false;
            }

            // By position, never by task alone: an offer answered before it awaited anything is the
            // runtime's one cached task for its answer, so two channels that could not show the
            // alert hand back the same task.
            var finished = waiting.FindIndex(w => w.Task == done);
            var (channel, task) = waiting[finished];
            waiting.RemoveAt(finished);
            if (DismissedOn(channel, task))
            {
                return true;
            }
        }

        logger.LogInformation("Alert {AlertId} could be shown on no channel of its people's", alert.AlertId);
        return false;
    }

    private TimeSpan LeftUntil(DateTimeOffset moment)
    {
        var left = moment - time.GetUtcNow();
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    // Where its people are: the deployment's channels and their household's own servers, never another
    // household's — the household of the server that raised it, or the alert's.
    private IReadOnlyList<IAlertChannel> Reached(IAlertChannel origin, ChannelAlertNotification alert) =>
        [.. channels.Serving(HouseholdChannels.HouseholdOf(origin).HouseholdId ?? alert.TenantId)];

    // A channel that failed, or was called off, has not dismissed it; what it failed with is logged
    // and nothing more, since the alert may still be dismissed somewhere else.
    private bool DismissedOn(IAlertChannel channel, Task<bool> task)
    {
        if (task.Exception is { } failure)
        {
            logger.LogWarning(failure.InnerException ?? failure,
                "Offering an alert on {ChannelId} failed; it is left to the other channels", channel.ChannelId);
        }

        return task.IsCompletedSuccessfully && task.Result;
    }

    private async Task SettleAsync(IAlertChannel channel, string alertId, bool dismissed)
    {
        try
        {
            await channel.SettleAlertAsync(alertId, dismissed, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Telling {ChannelId} that alert {AlertId} ended failed", channel.ChannelId, alertId);
        }
    }
}