using System.Runtime.ExceptionServices;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// Nobody approves for anyone else, and a person answers wherever they are. The question is put on
// the channel its turn delivers to, the anchor below, and — when the turn acts for an
// account — offered to that account on every other channel that can reach a person wherever they
// are (the chat client's notification, their Telegram private chat). The first answer wins; every
// other channel is told it was answered elsewhere and its call is called off.
//
// The anchor is authoritative about ending the question: its answer, its refusal and its time-out
// all end it, as they did before anything was offered. Only an anchor that could not show the
// question to anyone defers to the offers, for a window, so a voice turn whose satellite went away
// is not refused while its person holds Telegram — and is never held open for good either. An
// offer that is not answered never ends anything.
//
// A turn acting for nobody (the voice guest, a fire nobody stamped) has nobody to find elsewhere,
// so it is asked on the anchor alone, under that channel's own rule.
public sealed class ApprovalRelay(
    // Where the conversation's first turn delivers. A later one may come from another channel.
    IChannelConnection opening,
    // The channels that may be offered the question: the deployment's and the turn's household's own,
    // read as each question is asked, so a connection that appeared since is offered it too.
    IEnumerable<IChannelConnection> channels,
    ILogger logger,
    TimeProvider time,
    IAccountStanding? standing = null,
    // Optional as the standing is: with none, nothing is ever waived.
    IApprovalWaivers? waivers = null) : IToolApprovalHandler
{
    // How often a waiting question asks whether its asker is still somebody the agent acts for. The
    // standing is the household view's, kept a minute and dropped on the announcement, so this is the
    // grain a disabling reaches a question at, not a cost.
    public static readonly TimeSpan StandingCheck = TimeSpan.FromSeconds(15);

    // How soon a question already waiting notices its asker waived the conversation's approvals: from the menu,
    // from another channel, or on another question of the same message.
    public static readonly TimeSpan WaiverCheck = TimeSpan.FromSeconds(1);

    // As long as Telegram has always waited for a tap: long enough to reach a phone, short enough
    // that a turn nobody could be asked in does not hold its conversation.
    public static readonly TimeSpan UnshownWindow = TimeSpan.FromMinutes(2);

    public async Task<ToolApprovalResult> RequestApprovalAsync(ApprovalAsk ask, CancellationToken ct)
    {
        var anchor = DeliveredTo(ask.Turn);
        if (ask.Asker is not { } asker)
        {
            return await AskAsync(anchor, ask, ct) ?? ToolApprovalResult.Rejected;
        }

        var asking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var offered = channels.Where(c => c != anchor).ToList();
        var anchorTask = AskAsync(anchor, ask, asking.Token);
        var waiting = offered
            .Select(channel => (Channel: channel, Task: channel.OfferApprovalAsync(ask, asking.Token)))
            .Prepend((Channel: anchor, Task: anchorTask))
            .ToList();
        var window = Task.Delay(Timeout.InfiniteTimeSpan, asking.Token);
        // A member disabled while their question waits can answer it nowhere any more, and the agent
        // acts for them no longer: it is refused everywhere it shows instead of holding the turn
        // until they are re-enabled.
        var disabled = standing is null
            ? Task.Delay(Timeout.InfiniteTimeSpan, asking.Token)
            : DisabledAsync(asker, asking.Token);
        var waived = waivers is null || !ask.Waivable
            ? Task.Delay(Timeout.InfiniteTimeSpan, asking.Token)
            : WaivedAsync(ask, asking.Token);
        Exception? anchorFailure = null;

        try
        {
            while (waiting.Count > 0)
            {
                var done = await Task.WhenAny(waiting.Select(w => w.Task).Append(window).Append(disabled).Append(waived));
                ct.ThrowIfCancellationRequested();
                if (done == window)
                {
                    break;
                }

                if (done == disabled)
                {
                    logger.LogInformation(
                        "Approval {ApprovalId} is refused: its asker {UserId} was disabled while it waited",
                        ask.ApprovalId, asker.UserId);
                    _ = SettleAsync(ask, winner: null, ToolApprovalResult.Rejected, asking);
                    return ToolApprovalResult.Rejected;
                }

                if (done == waived)
                {
                    var released = await StillTheAskersAsync(ask, ToolApprovalResult.AutoApproved, ct);
                    _ = SettleAsync(ask, winner: null, released, asking);
                    return released;
                }

                // By position, never by task alone: an offer answered before it awaited anything is
                // the runtime's one cached task for its answer, so two channels that could not show
                // the question hand back the same task.
                var finished = waiting.FindIndex(w => w.Task == done);
                var (channel, task) = waiting[finished];
                waiting.RemoveAt(finished);
                var answer = AnswerOf(channel, task);
                if (answer is { } given)
                {
                    var result = await StillTheAskersAsync(ask, given, ct);
                    // A question no waiver answers gives none either: only a page or a message drawn before its
                    // channel knew the code still offers one from it.
                    if (result is ToolApprovalResult.ApprovedForConversation && ask.Waivable)
                    {
                        await WaiveAsync(ask, asker, ct);
                    }

                    _ = SettleAsync(ask, channel, result, asking);
                    return result;
                }

                if (channel == anchor)
                {
                    window = Task.Delay(UnshownWindow, time, asking.Token);
                    anchorFailure = task.Exception?.InnerException;
                }
            }

            // Nobody answered anywhere. An anchor that failed fails the call as it always did, so a
            // channel that is not connected still reads as one; one that only could not show the
            // question is a refusal, as a question nobody can see always was (ADR-0035).
            if (anchorFailure is not null)
            {
                ExceptionDispatchInfo.Throw(anchorFailure);
            }

            await asking.CancelAsync();
            asking.Dispose();
            return ToolApprovalResult.Rejected;
        }
        catch
        {
            await asking.CancelAsync();
            asking.Dispose();
            throw;
        }
    }

    public Task<bool> AreApprovalsWaivedAsync(
        string conversationId, ConversationContext? turn, CancellationToken cancellationToken) =>
        Principal.Of(turn)?.Account is { } person
            ? IsWaivedAsync(conversationId, person, cancellationToken)
            : Task.FromResult(false);

    // A waiver that cannot be read is none: its person is asked, as they were before they gave it.
    private async Task<bool> IsWaivedAsync(string conversationId, Account person, CancellationToken ct)
    {
        try
        {
            return waivers is not null && await waivers.IsWaivedAsync(conversationId, person, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Whether {UserId} waived the approvals of {ConversationId} could not be read",
                person.UserId, conversationId);
            return false;
        }
    }

    // Before the turn goes on, so its very next call finds it. One that cannot be kept costs the waiver and not
    // the yes it came with: the person is asked again.
    private async Task WaiveAsync(ApprovalAsk ask, Account asker, CancellationToken ct)
    {
        try
        {
            await (waivers?.SetAsync(ask.ConversationId, asker, waived: true, ct) ?? Task.CompletedTask);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The approvals {UserId} waived in {ConversationId} could not be kept as waived",
                asker.UserId, ask.ConversationId);
        }
    }

    private async Task WaivedAsync(ApprovalAsk ask, CancellationToken ct)
    {
        do
        {
            await Task.Delay(WaiverCheck, time, ct);
        } while (!await IsWaivedAsync(ask.ConversationId, ask.Asker!, ct));
    }

    // Asked where the turn asked alone: a question belongs to the work in front of the person, and
    // nothing waits on it but that work.
    // A channel that failed while it waited has not answered: the turn goes on unanswered.
    public async Task<string?> AskQuestionAsync(QuestionAsk ask, CancellationToken cancellationToken)
    {
        // Whoever spoke to a satellite is looking at no screen, wherever their conversation is drawn: a
        // card in the chat would wait on somebody standing at a speaker (user's decision, 2026-12-14).
        if (ask.Turn?.Principal?.ChannelId is { } spokenTo && channels.Any(c => c.ChannelId == spokenTo && c.AttachOnly))
        {
            return null;
        }

        try
        {
            return await DeliveredTo(ask.Turn).AskQuestionAsync(ask, cancellationToken) is { } answer
                   && await StillTheAskersAsync(ask, cancellationToken)
                ? answer
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Question {QuestionId} went unanswered: {ChannelId} failed while it waited",
                ask.QuestionId, DeliveredTo(ask.Turn).ChannelId);
            return null;
        }
    }

    // As an approval's yes (StillTheAskersAsync below): an answer is its asker's word only while the
    // agent still acts for them, and one whose asker cannot be checked is nobody's.
    private async Task<bool> StillTheAskersAsync(QuestionAsk ask, CancellationToken ct)
    {
        if (standing is null || ask.Asker is not { } asker)
        {
            return true;
        }

        try
        {
            return await standing.StandingAsync(asker, ct) == AccountStanding.Active;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Question {QuestionId} goes unanswered: the standing of {UserId} could not be read",
                ask.QuestionId, asker.UserId);
            return false;
        }
    }

    public Task<bool> TakesFilesAsync(ConversationContext? turn, CancellationToken cancellationToken) =>
        DeliveredTo(turn).TakesFilesAsync(cancellationToken);

    private IChannelConnection DeliveredTo(ConversationContext? turn) =>
        turn is null || turn.Origin.ChannelId == opening.ChannelId
            ? opening
            : channels.FirstOrDefault(c => c.ChannelId == turn.Origin.ChannelId) ?? opening;

    // A connection replaced while the question waits ends its call cancelled, as a stop does, with nobody having
    // stopped anything. It is said as the failure it is: a cancellation names no failure, and is a turn's stop to
    // whoever catches it.
    private static async Task<ToolApprovalResult?> AskAsync(IChannelConnection anchor, ApprovalAsk ask, CancellationToken ct)
    {
        try
        {
            return await anchor.AskApprovalAsync(ask, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"The connection to {anchor.ChannelId} was lost while the approval waited; nobody answered it.", ex);
        }
    }

    // A channel that failed, or was called off, has not answered; what it failed with is logged and
    // nothing more, since the question may still be answered somewhere else.
    private ToolApprovalResult? AnswerOf(IChannelConnection channel, Task<ToolApprovalResult?> task)
    {
        if (task.IsCompletedSuccessfully)
        {
            return task.Result;
        }

        if (task.Exception is { } failure)
        {
            logger.LogWarning(failure.InnerException ?? failure,
                "Approval on {ChannelId} failed; the question is left to the other channels", channel.ChannelId);
        }

        return null;
    }

    // Asked again each StandingCheck; a standing that cannot be read refuses nothing here — an outage
    // is not a disabling — and the answer, when it comes, is checked once more.
    private async Task DisabledAsync(Account asker, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(StandingCheck, time, ct);
            try
            {
                if (await standing!.StandingAsync(asker, ct) == AccountStanding.Disabled)
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "The standing of {UserId} could not be read while their approval waits", asker.UserId);
            }
        }
    }

    // An answer that lets something through is the asker's word only while the agent still acts for
    // them: a channel may hold who a sender is for minutes (Telegram's link cache), so a member
    // disabled since could still approve there. One whose asker cannot be checked is refused, as a
    // turn whose person cannot be checked is. A refusal needs nobody's standing.
    private async Task<ToolApprovalResult> StillTheAskersAsync(ApprovalAsk ask, ToolApprovalResult given, CancellationToken ct)
    {
        if (standing is null || ask.Asker is not { } asker
            || !given.LetsThrough())
        {
            return given;
        }

        try
        {
            if (await standing.StandingAsync(asker, ct) == AccountStanding.Active)
            {
                return given;
            }

            logger.LogInformation("Approval {ApprovalId} is refused: its asker {UserId} is disabled", ask.ApprovalId, asker.UserId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Approval {ApprovalId} is refused: the standing of {UserId} could not be read",
                ask.ApprovalId, asker.UserId);
        }

        return ToolApprovalResult.Rejected;
    }

    // Off the turn: the answer is in, and telling the others is no reason to make the tool wait.
    // Settled before being called off, so a channel still showing the question says who answered it
    // rather than only taking it down.
    // With no winner — refused for a disabling, let through by a waiver — every channel is told, the one the turn asked in too.
    private async Task SettleAsync(
        ApprovalAsk ask, IChannelConnection? winner, ToolApprovalResult result, CancellationTokenSource asking)
    {
        try
        {
            await Task.WhenAll(channels.Where(c => c != winner).Select(async channel =>
            {
                try
                {
                    await channel.SettleApprovalAsync(ask.ApprovalId, result, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Telling {ChannelId} that approval {ApprovalId} was answered elsewhere failed",
                        channel.ChannelId, ask.ApprovalId);
                }
            }));
        }
        finally
        {
            await asking.CancelAsync();
            asking.Dispose();
        }
    }
}