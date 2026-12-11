using System.Text.Json;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.WebChat;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// Internal because the turn is: this is the one place a reply's wire record is built, and it is
// built out of the turn that produced the update.
// readImages: where the pictures a tool showed the model rest, copied from there to a channel that draws
// tool calls; none on a host keeping no read images, whose calls then name no pictures.
internal class ReplyDispatcher(ILogger logger, IReadImageStore? readImages = null)
{
    public const string PausedErrorType = "ChannelPaused";

    // What delivering one update came to: whether any of its content reached a target, the turn keys a
    // channel answered were handed back by a stop (ReplyReceipt), which the conversation must not run, and
    // the steers it drew together at a turn's end, which the conversation runs as one turn.
    public sealed record Delivery(
        bool DeliveredContent, IReadOnlyList<string> ReturnedTurnKeys, IReadOnlyList<string> SteeredTogether);

    public async Task<Delivery> DeliverUpdateAsync(
        AgentResponseUpdate update, Turn turn, CancellationToken ct)
    {
        var deliveredContent = false;
        List<string> returned = [];
        IReadOnlyList<string> together = [];
        foreach (var mapped in MapResponseUpdate(update))
        {
            var receipts = await Task.WhenAll(turn.Targets
                .Where(target => Shows(target.Channel, mapped.ContentType))
                .Select(target => DeliverToTargetAsync(target, mapped, update.MessageId, turn, ct)));

            // A tool call is no reply yet: the first reply is still the first thing said.
            deliveredContent |= mapped.ContentType is not (ReplyContentType.StreamComplete
                                    or ReplyContentType.ToolCall or ReplyContentType.ToolResult or ReplyContentType.Data)
                                && receipts.Any(r => r is not null);
            returned.AddRange(receipts.SelectMany(r => r?.ReturnedTurnKeys ?? []));
            together = receipts.Select(r => r?.SteeredTogether).FirstOrDefault(keys => keys is { Count: > 0 }) ?? together;
        }

        foreach (var error in update.Contents.OfType<ErrorContent>())
        {
            turn.Metrics.Publish(new ErrorEvent
            {
                Service = "agent",
                ErrorType = error.ErrorCode ?? "Unknown",
                Message = error.Message
            });
        }

        return new Delivery(deliveredContent, returned, together);
    }

    private static bool Shows(IChannelConnection channel, ReplyContentType kind) => kind switch
    {
        ReplyContentType.Reasoning => channel.ShowsReasoning,
        ReplyContentType.ToolCall => channel.ShowsToolCalls,
        ReplyContentType.ToolResult => channel.ShowsToolCalls && channel.ShowsToolResults,
        _ => true
    };

    // The one place a reply's wire record is built. Everything a chunk says is decided above; the
    // conversation is the one part that belongs to the target rather than to the chunk, and the
    // turn key is what lets the far end tell this turn's answer from a previous one's.
    // Null when the target could not be delivered to.
    //
    // Every target is waited for before the next update, so one whose channel is paused would hold the
    // reply up everywhere. A turn's only target is waited for: there is nobody else. With several, the
    // turn leaves a paused one behind for good, even partway through a send: what came later would
    // follow a gap. Only the end of its stream still follows, off the turn, so nothing there stays open.
    private async Task<ReplyReceipt?> DeliverToTargetAsync(
        DeliveryTarget target, MappedChunk mapped, string? messageId, Turn turn, CancellationToken ct)
    {
        var link = turn.Targets.Count > 1 ? target.Channel.Link : null;
        if (link is { IsConnected: false })
        {
            LeaveBehind(target, Task.CompletedTask, turn);
        }

        if (turn.LeftBehind.TryGetValue(target, out var last))
        {
            if (mapped.ContentType is ReplyContentType.StreamComplete)
            {
                _ = CompleteAsync(target, mapped, messageId, turn, last);
            }

            return null;
        }

        try
        {
            var sending = SendAsync(target, mapped, messageId, turn, ct);
            if (link is null || await IsAnsweredAsync(sending, link, ct))
            {
                return await sending;
            }

            LeaveBehind(target, sending, turn);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Isolate per-target delivery failures: one channel being down must not
            // abort delivery to the other targets or tear down the agent run (which
            // would also suppress its schedule-execution metric). A cancellation that
            // is not the turn's own is one of them, and no stop.
            Failed(target, turn, ex.GetType().Name, ex.Message, ex);
            return null;
        }
    }

    private async Task<ReplyReceipt> SendAsync(
        DeliveryTarget target, MappedChunk mapped, string? messageId, Turn turn, CancellationToken ct)
    {
        var content = mapped.Answer is { } answer ? await ToolResultForAsync(answer, target, turn, ct) : mapped.Content;
        return await target.Channel.SendReplyAsync(
            new SendReplyParams
            {
                ConversationId = target.ConversationId,
                Content = content,
                ContentType = mapped.ContentType,
                IsComplete = mapped.IsComplete,
                MessageId = messageId,
                TurnKey = turn.TurnKey,
                AgentInitiated = turn.AgentInitiated
            },
            ct);
    }

    // False when its channel paused first. What is being sent is not called off: it may have arrived.
    private static async Task<bool> IsAnsweredAsync(Task sending, IChannelLink link, CancellationToken ct)
    {
        using var answered = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = await Task.WhenAny(sending, link.DroppedAsync(answered.Token));
        await answered.CancelAsync();
        ct.ThrowIfCancellationRequested();
        return first == sending || sending.IsCompleted;
    }

    // Said once, as a target that could not be delivered to: the turn goes on without it.
    private void LeaveBehind(DeliveryTarget target, Task last, Turn turn)
    {
        if (turn.LeftBehind.TryAdd(target, last))
        {
            Failed(target, turn, PausedErrorType, $"{target.Channel.ChannelId} paused while a reply was being sent to it");
        }
    }

    // Off the turn, and after what was being sent when it was left behind. It waits for the channel as
    // anything sent to it does, until it is back or its tunnel has closed.
    private async Task CompleteAsync(
        DeliveryTarget target, MappedChunk complete, string? messageId, Turn turn, Task last)
    {
        await last.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await SendAsync(target, complete, messageId, turn, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not end the reply that {ChannelId} was left behind in", target.Channel.ChannelId);
        }
    }

    private void Failed(DeliveryTarget target, Turn turn, string errorType, string message, Exception? ex = null)
    {
        logger.LogWarning(ex, "Failed to deliver reply to {ChannelId}; skipping target: {Reason}",
            target.Channel.ChannelId, message);
        turn.Metrics.Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = errorType,
            Message = message
        });
    }

    private static string Wire(ToolCallStep step) => JsonSerializer.Serialize(step, ChannelProtocol.SerializerOptions);

    // A call's answer is written per target: the pictures it showed the model are copied to that target
    // first, under the references its own conversation names them by (ToolImages), and the step names them.
    // A picture whose bytes are gone, or that the channel would not keep, is left out rather than failing
    // the answer.
    private async Task<string> ToolResultForAsync(FunctionResultContent answer, DeliveryTarget target, Turn turn, CancellationToken ct)
    {
        var step = ToolSteps.Result(answer);
        if (readImages is null || turn.Targets.Count == 0)
        {
            return Wire(step);
        }

        // The model's pictures are kept under the conversation the turn's context names, its first target's.
        var keyedUnder = turn.Targets[0].ConversationId;

        List<AttachmentReference> kept = [];
        foreach (var image in ToolImages.Of(answer, target.ConversationId))
        {
            try
            {
                if (await readImages.GetAsync(keyedUnder, image.StoreKey, ct) is { } read)
                {
                    var reference = image.Reference with { SizeBytes = read.Bytes.LongLength };
                    await target.Channel.StoreAttachmentAsync(target.ConversationId, reference, read.Bytes, ct);
                    kept.Add(image.Reference);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not copy the picture {Key} to {ChannelId}", image.StoreKey, target.Channel.ChannelId);
            }
        }

        return Wire(kept.Count > 0 ? step with { Images = kept } : step);
    }

    // Answer: a call's answer, whose wire record is written per target (ToolResultForAsync).
    private sealed record MappedChunk(
        string Content, ReplyContentType ContentType, bool IsComplete, FunctionResultContent? Answer = null);

    private static IEnumerable<MappedChunk> MapResponseUpdate(AgentResponseUpdate update)
    {
        foreach (var aiContent in update.Contents)
        {
            MappedChunk? mapped = aiContent switch
            {
                TextContent text when !string.IsNullOrEmpty(text.Text)
                    => new MappedChunk(text.Text, ReplyContentType.Text, false),
                TextReasoningContent reasoning when !string.IsNullOrEmpty(reasoning.Text)
                    => new MappedChunk(reasoning.Text, ReplyContentType.Reasoning, false),
                // A call as the model wrote it, and its answer once it ran, shaped as a page reads them.
                FunctionCallContent call
                    => new MappedChunk(Wire(ToolSteps.Call(call)), ReplyContentType.ToolCall, false),
                FunctionResultContent result
                    => new MappedChunk("", ReplyContentType.ToolResult, false, result),
                // What a worker did inside a call, as steps of that call: the kind a channel that shows
                // calls already reads, since one from before a kind of its own would refuse the send.
                WorkerActivityContent worker
                    => new MappedChunk(
                        Wire(new ToolCallStep { CallId = worker.CallId, Steps = worker.Steps }), ReplyContentType.ToolCall, false),
                ErrorContent error
                    => new MappedChunk(error.Message, ReplyContentType.Error, false),
                StreamCompleteContent
                    => new MappedChunk(string.Empty, ReplyContentType.StreamComplete, true),
                // Only a turn whose server asked for it makes one, and that server is its one target.
                TurnDataContent data
                    => new MappedChunk(data.Json, ReplyContentType.Data, false),
                _ => null
            };

            if (mapped is { } value)
            {
                yield return value;
            }
        }
    }
}