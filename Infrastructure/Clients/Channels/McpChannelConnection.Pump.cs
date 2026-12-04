using System.Diagnostics;
using System.Text.Json;
using Domain.Channels;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Clients.Channels;

// Polling channel_receive, and turning what it hands over into messages and alert signals.
public sealed partial class McpChannelConnection
{
    private const string CancelCommandContent = "/cancel";

    private static readonly TimeSpan _minBackoff = TimeSpan.FromSeconds(1);

    // Shared with the liveness contract: ChannelInbox's freshness window is a fully held poll plus one of
    // these pauses, so raising this alone makes channel servers read a retrying pump as a disconnected agent.
    private static readonly TimeSpan _maxBackoff =
        TimeSpan.FromMilliseconds(ChannelProtocol.MaxReceiveRetryBackoffMs);

    // Long enough that only a poll the server never really held misses it, short enough that a genuinely
    // short-waiting server mistaken for a spin costs milliseconds.
    private static readonly TimeSpan _minHonouredWait =
        TimeSpan.FromMilliseconds(ChannelProtocol.DefaultReceiveWaitMs / 2.0);
    private static readonly TimeSpan _earlyEmptyThrottle = TimeSpan.FromMilliseconds(250);

    // One displaced poll is routine: our own reconnect's fresh poll retires the dying pump's. A run of them
    // is another process polling the same subscriber id (two agents on one channel server), each message
    // reaching one of the two at random. Three in a row is past any reconnect; the re-warn comes about once
    // a minute at the 250ms throttle.
    private const int SplitStreamWarnThreshold = 3;
    private const int SplitStreamRewarnEvery = 240;

    // Pulled, not pushed: a stateless server cannot address a session, so the agent long-polls
    // channel_receive.
    private async Task PumpAsync(McpClient client, CancellationToken ct)
    {
        var subscriberId = $"{ChannelProtocol.ChannelClientNamePrefix}{ChannelId}";
        var backoff = _minBackoff;
        var consecutiveEarlyEmpties = 0;

        while (!ct.IsCancellationRequested)
        {
            TimeSpan pause;
            try
            {
                if (await PollOnceAsync(client, subscriberId, ct))
                {
                    // Items delivered, or the wait honoured in full: re-poll at once.
                    backoff = _minBackoff;
                    consecutiveEarlyEmpties = 0;
                    continue;
                }

                consecutiveEarlyEmpties++;
                if (consecutiveEarlyEmpties == SplitStreamWarnThreshold ||
                    consecutiveEarlyEmpties % SplitStreamRewarnEvery == 0)
                {
                    logger?.LogWarning(
                        "{Tool} on {ChannelId} was displaced {Count} polls in a row; another process " +
                        "is likely polling subscriber id {SubscriberId} and splitting the stream — " +
                        "each message reaches exactly one of the two processes",
                        ChannelProtocol.ReceiveTool, ChannelId, consecutiveEarlyEmpties, subscriberId);
                }
                else
                {
                    logger?.LogDebug(
                        "{Tool} came back empty early on {ChannelId}; throttling the next poll",
                        ChannelProtocol.ReceiveTool, ChannelId);
                }

                pause = _earlyEmptyThrottle;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "channel_receive failed on {ChannelId}; retrying", ChannelId);
                pause = backoff;
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, _maxBackoff.TotalSeconds));
                // An error is not displacement evidence; a rival poller produces clean empties.
                consecutiveEarlyEmpties = 0;
            }

            try
            {
                await Task.Delay(pause, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // False when the batch came back empty before a meaningful share of the wait: a displaced waiter, which
    // the inbox retires instantly. Re-polling on it with no pause is how a stray second poller spins a core.
    private async Task<bool> PollOnceAsync(McpClient client, string subscriberId, CancellationToken ct)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var call = await client.CallToolAsync(
            ChannelProtocol.ReceiveTool,
            new Dictionary<string, object?>
            {
                ["subscriberId"] = subscriberId,
                ["maxWaitMs"] = ChannelProtocol.DefaultReceiveWaitMs,
                ["poller"] = _poller,
                ["received"] = _received
            },
            cancellationToken: ct);

        var text = call.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        if (call.IsError == true || string.IsNullOrEmpty(text))
        {
            // Not a batch: the back-off path, rather than spinning against a server that keeps answering so.
            throw new InvalidOperationException($"{ChannelProtocol.ReceiveTool} returned no batch: {text}");
        }

        var batch = JsonSerializer.Deserialize<ChannelReceiveResult>(text, ChannelProtocol.SerializerOptions);
        var items = batch?.Items ?? [];
        foreach (var item in items)
        {
            Dispatch(item);
        }

        // Named as received once every item of it is in hand; an unnumbered batch names nothing.
        if (batch?.Batch is { } number)
        {
            _received = number;
        }

        return items.Count > 0 || Stopwatch.GetElapsedTime(startedAt) >= _minHonouredWait;
    }

    private void Dispatch(ChannelInboxItem item)
    {
        switch (item.Kind)
        {
            case ChannelInboxItemKind.Message:
                HandleChannelMessageNotification(
                    JsonSerializer.SerializeToElement(item.Message, ChannelProtocol.SerializerOptions));
                break;
            case ChannelInboxItemKind.Cancel:
                HandleChannelCancelNotification(
                    JsonSerializer.SerializeToElement(item.Cancel, ChannelProtocol.SerializerOptions));
                break;
            // An alert is no turn: it goes to the relay that rings it, never to a conversation.
            case ChannelInboxItemKind.Alert when item.Alert is { } alert:
                _alertChannel.Writer.TryWrite(new AlertSignal.Ring(alert));
                break;
            case ChannelInboxItemKind.AlertStopped when item.AlertStopped is { } stopped:
                _alertChannel.Writer.TryWrite(new AlertSignal.Stop(stopped.AlertId));
                break;
            default:
                logger?.LogWarning("Discarding a {Kind} inbox item on {ChannelId} with nothing in it", item.Kind, ChannelId);
                break;
        }
    }

    private async Task StopPumpAsync()
    {
        if (_pumpCts is null)
        {
            return;
        }

        await _pumpCts.CancelAsync();
        if (_pumpTask is not null)
        {
            try
            {
                await _pumpTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _pumpCts.Dispose();
        _pumpCts = null;
        _pumpTask = null;
    }

    public void HandleChannelMessageNotification(JsonElement payload)
    {
        ChannelMessageNotification? notification;
        try
        {
            notification = ChannelProtocol.Deserialize<ChannelMessageNotification>(payload);
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "Discarding malformed channel/message notification on {ChannelId}", ChannelId);
            return;
        }

        if (notification is null)
        {
            return;
        }

        var message = new ChannelMessage
        {
            ConversationId = notification.ConversationId,
            Content = notification.Content,
            Sender = notification.Sender,
            ChannelId = ChannelId,
            AgentId = notification.AgentId,
            UserId = notification.UserId,
            Principal = notification.Principal,
            Assertion = notification.Assertion,
            CheckCallToken = notification.CheckCallToken,
            Delegation = notification.Delegation,
            FireReport = notification.FireReport,
            HouseholdId = notification.HouseholdId,
            ReplyTo = notification.ReplyTo,
            Origin = notification.Origin,
            Location = notification.Location,
            SatelliteId = notification.SatelliteId,
            DismissedAlert = notification.DismissedAlert,
            ConfigPatch = notification.ConfigPatch,
            RerunOf = notification.RerunOf,
            Continuation = notification.Continuation,
            Steer = notification.Steer,
            ResponseFormat = notification.ResponseFormat,
            AppTurn = notification.AppTurn,
            ReviewCopy = notification.ReviewCopy,
            TurnKey = notification.TurnKey,
            Attachments = notification.Attachments
        };

        _messageChannel.Writer.TryWrite(message);
    }

    public void HandleChannelCancelNotification(JsonElement payload)
    {
        ChannelCancelNotification? notification;
        try
        {
            notification = ChannelProtocol.Deserialize<ChannelCancelNotification>(payload);
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "Discarding malformed channel/cancel notification on {ChannelId}", ChannelId);
            return;
        }

        if (notification is null)
        {
            return;
        }

        var message = new ChannelMessage
        {
            ConversationId = notification.ConversationId,
            Content = CancelCommandContent,
            Sender = ChannelProtocol.SystemSender,
            ChannelId = ChannelId,
            AgentId = notification.AgentId,
            ReturnedTurnKeys = notification.ReturnedTurnKeys
        };

        _messageChannel.Writer.TryWrite(message);
    }
}