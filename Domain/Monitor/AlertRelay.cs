using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// An insistent alert for its people — one no satellite can ring, can say the words of, or was stopped on —
// rung wherever they are. A server raises it (the timers server has no channel of its own and holds no
// credential), and the agent, the one party holding every channel, offers it to each of them on each other
// channel that can show one: their chat clients with their push, their Telegram private chats. The first
// dismissal, any one's, ends it everywhere, as an approval's first answer does (ApprovalRelay): every
// channel, the one that raised it included, is settled and its offers called off.
//
// It ends three other ways: somebody whose it is to stop asks for it (./dismiss), or it is stopped at a satellite
// ringing it too, before the channels' turn came or after, and every channel still showing it stops; nothing
// could show it, and the server is told at once rather than holding it as ringing; or nobody dismissed it for
// as long as it rings, and it rings out everywhere. No turn is run and no model is asked.
//
// A channel that cannot be asked or told just now — its server away or starting, the call broken off — is
// again, until the alert could ring no longer.
//
// The connections are watched rather than read once: a household's own channel server's connection
// appears when its tunnel first opens, and what it raises is heard from then on.
public sealed class AlertRelay(
    IConnectionSet<IAlertChannel> channels, IRingingAlerts ringing, ILogger<AlertRelay> logger, TimeProvider time)
{
    // Between two tries of one thing on one channel that is not connected to anew meanwhile.
    private static readonly TimeSpan _askAgain = TimeSpan.FromSeconds(30);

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

    // Stopped by whoever may wherever they are, as a dismissal on a channel would.
    public async Task<IReadOnlyList<DismissedAlert>> DismissAsync(AlertDismissal asked) =>
        [.. (await ringing.StopAllAsync(asked.MayStop)).Select(alert => new DismissedAlert(alert.Text, alert.Kind))];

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
        if (ringing.Begin(alert) is not { } stopped)
        {
            return;
        }

        // What calls off the offers still open on each channel.
        var offering = new Dictionary<IAlertChannel, CancellationTokenSource>();
        try
        {
            using var rungOut = new CancellationTokenSource(LeftUntil(alert.EndsAt), time);
            using var over = CancellationTokenSource.CreateLinkedTokenSource(ct, stopped, rungOut.Token);
            var dismissed = await DismissedOnAChannelAsync(origin, alert, offering, over.Token, ct) || stopped.IsCancellationRequested;
            ringing.End(alert.AlertId);
            await over.CancelAsync();
            await SettleAsync(origin, alert, dismissed, offering, ct);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Alert {AlertId} could not be rung", alert.AlertId);
            }
        }
        finally
        {
            ringing.End(alert.AlertId);
            offering.Values.ToList().ForEach(open => open.Dispose());
        }
    }

    // False when it ended any other way than by one of its people dismissing it on a channel: stopped by ./dismiss
    // or on a satellite, rung out, shown nowhere, or the agent stopping.
    private async Task<bool> DismissedOnAChannelAsync(
        IAlertChannel origin, ChannelAlertNotification alert, Dictionary<IAlertChannel, CancellationTokenSource> offering,
        CancellationToken over, CancellationToken ct)
    {
        try
        {
            await Task.Delay(LeftUntil(alert.ChannelsFrom), time, over);
            foreach (var channel in channels.Where(channel => channel != origin && Reaches(channel, origin, alert)))
            {
                offering[channel] = CancellationTokenSource.CreateLinkedTokenSource(ct);
            }

            var offers = offering.SelectMany(open => alert.People.Select(person =>
                OfferAsync(open.Key, person, alert, over, open.Value.Token)));
            await foreach (var offer in Task.WhenEach(offers).WithCancellation(over))
            {
                if (await offer)
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (over.IsCancellationRequested)
        {
            return false;
        }

        logger.LogInformation("Alert {AlertId} could be shown on no channel of its people's", alert.AlertId);
        return false;
    }

    // Put to one of its people on one channel, for as long as it rings: true once they dismissed it there.
    private async Task<bool> OfferAsync(
        IAlertChannel channel, Account person, ChannelAlertNotification alert, CancellationToken over, CancellationToken calledOff)
    {
        var answer = AlertAnswer.NotNow;
        await UntilTakenAsync(channel, alert.AlertId, async () =>
        {
            answer = await channel.OfferAlertAsync(
                new OfferAlertParams
                {
                    AlertId = alert.AlertId,
                    Owner = person,
                    Text = alert.Text,
                    Kind = alert.Kind,
                    AgentId = alert.AgentId,
                    RingsFor = LeftUntil(alert.EndsAt)
                }, calledOff);
            return answer != AlertAnswer.NotNow;
        }, over);
        return answer == AlertAnswer.Dismissed;
    }

    // Every channel is told while it might ring yet, one the agent comes to hold later too: satellites whose voice
    // server is away ring on until it is told. The one it was dismissed on as well, which may show it to another
    // of its people, and the origin, which would hand it to the next agent.
    private async Task SettleAsync(
        IAlertChannel origin, ChannelAlertNotification alert, bool dismissed,
        IReadOnlyDictionary<IAlertChannel, CancellationTokenSource> offering, CancellationToken ct)
    {
        using var forgotten = new CancellationTokenSource(LeftUntil(alert.EndsAt) + _askAgain, time);
        using var until = CancellationTokenSource.CreateLinkedTokenSource(ct, forgotten.Token);
        var telling = new List<Task>();
        try
        {
            await foreach (var channel in channels.WatchAsync(until.Token))
            {
                if (Reaches(channel, origin, alert))
                {
                    telling.Add(TellAsync(channel, alert.AlertId, dismissed, offering.GetValueOrDefault(channel), until.Token));
                }
            }
        }
        catch (OperationCanceledException) when (until.IsCancellationRequested)
        {
        }

        await Task.WhenAll(telling);
    }

    // Its offers are called off only once it was told, so a channel still showing it says it was dismissed or rang
    // out rather than only taking it down.
    private async Task TellAsync(
        IAlertChannel channel, string alertId, bool dismissed, CancellationTokenSource? offering, CancellationToken until)
    {
        await UntilTakenAsync(channel, alertId, () => channel.SettleAlertAsync(alertId, dismissed, until), until);
        await (offering?.CancelAsync() ?? Task.CompletedTask);
    }

    // Tried at once, and as long as it comes to nothing again when the channel is next connected to, or in a while
    // where it is connected. What it failed with is logged and nothing more: the alert is the other channels' too.
    private async Task UntilTakenAsync(IAlertChannel channel, string alertId, Func<Task<bool>> taken, CancellationToken until)
    {
        do
        {
            // Read first, or a connection made while it was being tried would go unseen.
            var connected = channel.NextConnection;
            try
            {
                if (await taken())
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                if (!until.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Alert {AlertId} did not get through to {ChannelId}; it is tried again",
                        alertId, channel.ChannelId);
                }
            }

            try
            {
                await connected.WaitAsync(_askAgain, time, until);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        } while (!until.IsCancellationRequested);
    }

    private TimeSpan LeftUntil(DateTimeOffset moment)
    {
        var left = moment - time.GetUtcNow();
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    // Where its people are: the deployment's channels and their household's own servers, never another
    // household's — the household of the server that raised it, or the alert's.
    private static bool Reaches(IAlertChannel channel, IAlertChannel origin, ChannelAlertNotification alert) =>
        HouseholdChannels.HouseholdOf(channel).Serves(HouseholdChannels.HouseholdOf(origin).HouseholdId ?? alert.TenantId);
}