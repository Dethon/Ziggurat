using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Domain.Agents;
using Domain.Apps;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Extensions;
using Domain.Judgments;
using Domain.Metrics;
using Domain.Prompts;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Skills;
using Domain.Tools.FileSystem;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// Everything one conversation and one agent own for the length of the group: the pending-turn
// queue, the command dispatch, the delivery anchors, the agent, the restored thread and the
// session warmup. The order they are established in is the order of the statements below, so
// changing it is a local edit rather than an argument spread across ChatMonitor.
internal sealed class ConversationGroup(
    AgentKey agentKey,
    IConnectionSet<IChannelConnection> channels,
    IAgentFactory agentFactory,
    DeliveryTargetResolver targetResolver,
    ChatThreadResolver threadResolver,
    IMetricsPublisher metricsPublisher,
    IMemoryRecallHook? memoryRecallHook,
    ISkillPreloader? skillPreloader,
    AssertionVerifier assertions,
    DelegationVerifier? delegations,
    IAccountStanding? standing,
    // Whether the household a message acts for is suspended, asked of every message as it arrives.
    // Optional as the households' defaults are: a host with none suspends nobody.
    IAgentDefinitionProvider? households,
    ILogger logger,
    // What each agent's sessions last offered, shared by the monitor's groups: a group's first turn
    // judges its preload over it rather than waiting out its own warmup. None means every first
    // turn waits, as before.
    ISkillsOffered? skillsOffered = null,
    // A built app's check's call token, believed on an app turn alone. None believes no check.
    CheckCallVerifier? checks = null) : IAsyncDisposable
{
    // What a refused person is told (RefusalAnswers, which a channel may say in its own words).
    internal const string SuspendedAnswer = RefusalAnswers.Suspended;
    internal const string RefusedTurnAnswer = RefusalAnswers.NotVerified;
    internal const string DisabledAnswer = RefusalAnswers.Disabled;
    internal const string UncheckedAnswer = RefusalAnswers.Unchecked;
    internal const string WithoutKeyAnswer = RefusalAnswers.WithoutKey;
    internal const string NoAgentHereAnswer = RefusalAnswers.NoVoiceAgent;

    // The outer token: it ends with the monitor, not with a turn. The two establishing stages
    // that reach outside — minting the delivery targets and restoring the thread — run on it
    // rather than on the per-turn token, so a /cancel arriving mid-establish lets them finish
    // instead of leaving a conversation minted on one channel and unknown to the group, or a
    // half-read thread. The turn is dropped all the same: the warmup does start on the turn
    // token, so the wait on it raises the cancellation that RunTurnsSequentiallyAsync absorbs
    // to end the group.
    private CancellationToken _groupCt;

    // The group token: the outer one linked with the thread context's, so a /cancel or /clear
    // ends the turns.
    private CancellationToken _turnCt;

    private GroupState? _state;

    private readonly HouseholdStanding _standing = new(households, standing, logger);

    // The one this group resolved. Cancelling is addressed at it, so a group that fails after
    // a /cancel already replaced it under the same key cannot tear its successor down.
    private ChatThreadContext? _context;

    // Set once a turn has waited on the warmup, so its failure has already been reported as
    // that turn's failure.
    private bool _warmupSurfaced;

    // Held from the moment it is created, not from the moment the group is established, so a
    // failure between the two still disposes it.
    private DisposableAgent? _agent;

    // A turn the group has taken: the message as the agent believes it — its principal's account the
    // one its assertion or its delegation verified — and the identity that verified, which the turn
    // acts for to its end. Null for a fire no delegation stands behind, which acts for nobody.
    // The household this conversation is, once a turn naming one arrived or its topic said.
    private string? _household;

    private sealed record AdmittedTurn(IChannelConnection Channel, ChannelMessage Message, IdentityClaims? Identity)
    {
        // The account a person's own turn acts for; none for a fire, whoever its delegation names, and
        // none for the guest, who is nobody to compare with.
        public Account? Person => Message.Origin is null ? Identity?.Account : null;

        // A steer refused as it arrived, queued only to say it will not come: a turn gathering the steers
        // the channel drew together stops waiting for it. Never run.
        public bool Refused { get; init; }

        // Where it came in the order the pump admitted the group's turns.
        public long Order { get; init; }
    }

    // The turn running now and its steering handle, read by the message pump as a steer arrives. Set
    // before the turn starts setting up, so a steer arriving during its recall or warmup still cuts it
    // at its first tool boundary.
    private sealed record RunningTurn(Account? Person, TurnSteering Steering);

    private volatile RunningTurn? _running;

    // The turn keys a channel's stop handed back to their senders, for the group's life (a stop ends it):
    // asked by key when a stopped turn is kept, so a turn that started from one keeps nothing, whether it
    // was running when the cancel arrived or only about to.
    private readonly ConcurrentDictionary<string, byte> _returnedTurnKeys = new();

    // The steers a channel drew together where the turn they cut ended (ReplyReceipt.SteeredTogether), by
    // each of their keys: whichever of them is taken first runs as one turn with the rest.
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _steeredTogether = new();

    // How many turns the pump admitted, and, once a stop's cancel named what it handed back (ReturnedTurnKeys,
    // even none), how many it had admitted by then and on which channel. The pump's alone; read once the pump
    // is done, as the group ends. Such a channel hands back every message it has not drawn and sends nothing
    // after its cancel but a new stream's, so a person's message it sent before that cancel and does not
    // name is drawn — a steer, the send that opened the stream, a queued head written as it was sent: on the
    // person's page, and kept as stopped rather than dropped. A channel naming nothing (one from before)
    // keeps the old rule: whatever waited is dropped.
    private long _admitted;
    private long? _drawnBefore;
    private string? _stoppedOn;

    // Whether a stop (a /cancel) ended the group, rather than a clear, which discards the conversation whole.
    private bool _stopped;

    private sealed record GroupState(
        ChannelMessage AnchorMessage,
        IReadOnlyList<DeliveryTarget> Targets,
        AgentKey DeliveryKey,
        DisposableAgent Agent,
        AgentSession Thread,
        Task Warmup,
        // The group's publisher, naming the household its agent was built for: what its turns cost
        // in time and runs is that household's.
        IMetricsPublisher Metrics,
        // What the agent was built with, so a stale one is built again the same way.
        ApprovalRelay Approvals,
        string? TenantId,
        string ChannelId);

    public async IAsyncEnumerable<TurnUpdate> RunAsync(
        IAsyncGrouping<AgentKey, (IChannelConnection Channel, ChannelMessage Message)> messages,
        Action onGroupComplete,
        [EnumeratorCancellation] CancellationToken ct)
    {
        _groupCt = ct;

        // The context is what a /clear or /cancel disposes to end the group, and it carries the
        // completion callback and the turn token, so it exists before any message is read: a
        // command that found no live context would leave this group running against a context
        // resolved after it.
        var linked = TrySetUpContext(onGroupComplete);
        if (linked is null)
        {
            yield break;
        }

        using var linkedCts = linked;
        _turnCt = linkedCts.Token;

        await foreach (var update in RunTurnsSequentiallyAsync(messages))
        {
            yield return update;
        }
    }

    // The same protection the turn loop gives a half-built group, one stage earlier. Setting the
    // context up is the first thing the group does, and every step of it throws: resolving,
    // once the container has disposed the resolver at shutdown; registering the callback and
    // linking the token, on a context disposed between resolving it and using it — the same
    // shutdown race one step later, and the /cancel that replaced this group's context while it
    // was starting. Thrown out of RunAsync any of them would be swallowed by the monitor's
    // stream merge, leaving the grouping never completed and every later message for this
    // conversation queued into a group nobody reads. Completing the grouping here ends it, so a
    // message arriving after a resolver that is up again opens a fresh group.
    private CancellationTokenSource? TrySetUpContext(Action onGroupComplete)
    {
        try
        {
            var context = threadResolver.Resolve(agentKey);
            context.RegisterCompletionCallback(onGroupComplete);
            var linked = context.GetLinkedTokenSource(_groupCt);
            _context = context;
            return linked;
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Setting up the thread context failed for conversation {ConversationId} and agent {AgentId}; ending the group",
                agentKey.ConversationId, agentKey.AgentId);
            onGroupComplete();
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_agent is not null)
        {
            await _agent.DisposeAsync();
        }
    }

    // One turn at a time per group key — the (ConversationId, AgentId) of the incoming message.
    // Three pieces of state shared across a group's turns depend on this and are not defended
    // anywhere else: ToolApprovalChatClient's dynamically-approved tool set (an unsynchronised
    // HashSet mutated mid-turn), and OpenRouterChatClient's reasoning queue and cost/cached-token
    // queues (drained per update and per response, so two interleaved streams on one client
    // cross-attribute each other's values). Reintroducing concurrency here re-breaks all
    // three. Different group keys and the fan-out across delivery targets stay concurrent.
    //
    // The key is the message's own conversation, not the one the replies land in, so this is
    // not "one turn at a time per conversation": a schedule fire keyed on its synthetic id and
    // the user typing in the WebChat conversation it delivers into are two groups, and their
    // turns run concurrently against that one conversation and its persisted thread. The three
    // pieces of state above survive that because each group builds its own agent, and with it
    // its own chat client stack.
    //
    // Commands do NOT queue: /cancel is how the stop button reaches the monitor, so it has to
    // reach threadResolver while the turn it stops is still running. /clear is immediate for
    // the same reason — the user is discarding the thread, so the running turn must stop
    // writing into it and a queued turn must not run against it; the teardown acknowledges
    // what it drops. Reading messages in a separate loop keeps commands immediate and turns
    // sequential.
    private async IAsyncEnumerable<TurnUpdate> RunTurnsSequentiallyAsync(
        IAsyncGrouping<AgentKey, (IChannelConnection Channel, ChannelMessage Message)> messages)
    {
        var pending = Channel.CreateUnbounded<AdmittedTurn>();
        // The message pump is stopped on the way out. Without that, a turn that throws would
        // wait here for a message stream that has no reason to end, and the error would never
        // reach the monitor.
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(_turnCt);
        var reader = DispatchCommandsAndQueueTurnsAsync(messages, pending.Writer, pumpCts.Token);

        // Enumerated by hand rather than with await foreach, because reading is itself a
        // failure site: the pump folds anything it throws — a wire message that deserialized
        // with no content, say — into the channel, and it comes back out here. Out of an
        // await foreach that fault would pass both per-turn catches and leave RunAsync, where
        // the monitor's stream merge swallows it and the group stays registered and unread. It
        // ends the group instead, exactly like a turn that fails to set up.
        var queue = pending.Reader.ReadAllAsync(_turnCt).IgnoreCancellation(_turnCt).GetAsyncEnumerator();

        // Turns never run because the group ended first — a stop while their turn was set up, or before it
        // was taken — kept as stopped at the end when a stop drew them, else dropped; and turns whose run a
        // stop ended before it reached the history, kept the same way when drawn, and otherwise left as the
        // run left them.
        List<AdmittedTurn> unstarted = [];
        List<AdmittedTurn> unsettled = [];

        try
        {
            while (true)
            {
                bool hasTurn;
                try
                {
                    hasTurn = await queue.MoveNextAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex,
                        "The message pump failed for conversation {ConversationId} and agent {AgentId}; ending the group",
                        agentKey.ConversationId, agentKey.AgentId);
                    await EndFailedSetupAsync();
                    break;
                }

                if (!hasTurn)
                {
                    break;
                }

                var x = queue.Current;
                if (x.Refused)
                {
                    continue;
                }

                // The reader hands over items it already buffered even after the token fired,
                // so a turn queued behind the one a /clear or /cancel just ended would start
                // against the torn-down group. It is dropped instead, and acknowledged below.
                if (_turnCt.IsCancellationRequested)
                {
                    unstarted.Add(x);
                    break;
                }

                // A channel answered the last turn's end naming this one as handed back by a stop: its words
                // are in its sender's composer, and the cancel that names it too may come only after it ran.
                if (IsReturned(x))
                {
                    LogDroppedTurn(logger, x.Message);
                    continue;
                }

                // Gathered before the turn is the running one: a steer arriving meanwhile signals nothing, so
                // no message of the turn can cut the turn it is in.
                var together = await SteeredWithAsync(x, pending.Reader);
                if (_turnCt.IsCancellationRequested)
                {
                    unstarted.AddRange(together);
                    break;
                }

                var steering = new TurnSteering(x.Message.TurnKey, _returnedTurnKeys.ContainsKey);
                _running = new RunningTurn(x.Person, steering);
                IAsyncEnumerable<TurnUpdate> turn;
                try
                {
                    turn = await RunTurnAsync(x, together, steering);
                }
                catch (OperationCanceledException) when (_turnCt.IsCancellationRequested)
                {
                    // A /cancel or /clear mid-setup: the context dispose that raised this
                    // already completed the group. The filter is what tells that apart from a
                    // cancellation nobody asked for — the establishing stages run on the group
                    // token, and an HttpClient timeout inside minting a conversation or
                    // restoring the thread arrives as a TaskCanceledException. Without it that
                    // timeout would break out of here with the group never completed, leaving
                    // every later message queued into a channel nobody reads.
                    await ObserveAbandonedWarmupAsync();
                    unstarted.AddRange(together);
                    break;
                }
                catch (HouseholdWithoutKeyException ex)
                {
                    // Refused before any model was asked. The group ends as a failed setup does, so the
                    // next message is built afresh and runs once the household has set a key.
                    await RefuseWithoutKeyAsync(x, ex.HouseholdId);
                    await EndUnsetUpAsync(together, x.Message.Origin is null ? WithoutKeyAnswer : null);
                    await EndFailedSetupAsync();
                    break;
                }
                catch (AgentNotFoundException ex)
                {
                    // The household has no agent of that id. Ends the group as a failed setup does, so
                    // the next message is built afresh — once an owner adds the agent it answers.
                    await RefuseWithoutAgentAsync(x, ex);
                    await EndUnsetUpAsync(together, WithoutAgentAnswer(x, ex));
                    await EndFailedSetupAsync();
                    break;
                }
                catch (Exception ex)
                {
                    // A turn that fails to set up — the state store down while restoring the
                    // thread, say — must not leave the group half-built: an exception thrown
                    // out of here is swallowed by the monitor's stream merge, the group would
                    // stay registered, and every later message for this conversation would
                    // queue into it unread until restart. Cancelling the context completes
                    // the group, so the next message opens a fresh one.
                    // The person is told, as a failed turn ends: left unanswered, their message stood
                    // in the chat with nothing under it and only this log knew why.
                    logger.LogError(ex,
                        "Turn setup failed for conversation {ConversationId} and agent {AgentId}; ending the group",
                        agentKey.ConversationId, agentKey.AgentId);
                    if (x.Message.Origin is null)
                    {
                        await AnswerRefusedAsync(x.Channel, x.Message, RefusalAnswers.SetupFailed);
                    }

                    await EndUnsetUpAsync(together, x.Message.Origin is null ? RefusalAnswers.SetupFailed : null);
                    await EndFailedSetupAsync();
                    break;
                }

                await foreach (var update in turn.IgnoreCancellation(_turnCt))
                {
                    yield return update;
                }

                _running = null;
                logger.LogDebug(
                    "Turn of conversation {ConversationId} ended: cancelled {Cancelled}, stopped {Stopped}, settled by the history {Settled}",
                    agentKey.ConversationId, _turnCt.IsCancellationRequested, _stopped, steering.IsSettled);

                // Stopped before its run reached the history, which then decided nothing about it.
                if (_turnCt.IsCancellationRequested && !steering.IsSettled)
                {
                    unsettled.AddRange(together);
                }
            }
        }
        finally
        {
            try
            {
                await tearDownAsync();
            }
            finally
            {
                // Ended only once the group before it ended, so a group waiting for this one waits for every
                // group before it too.
                await AfterPredecessorAsync();
                _context?.End();
            }
        }

        async Task tearDownAsync()
        {
            _running = null;
            await queue.DisposeAsync();
            await pumpCts.CancelAsync();
            await reader;
            // Anything the pump queued before the group ended is dropped by that end — a /clear
            // or /cancel dispatched behind it, a setup failure, a shutdown — unless a stop drew it
            // (KeepDrawnAsync). Dropping is the decided semantics (the command's immediacy is its
            // point); vanishing silently is not, so each dropped turn is named. What the pump never
            // read was sent after whatever ended the group: the grouping hands it to a fresh group
            // as the context's end completes it, so the drain of the grouping below finds something
            // only when the group ended some other way. The pump is done, so between them these two
            // drains cover everything.
            while (pending.Reader.TryRead(out var dropped))
            {
                if (!dropped.Refused)
                {
                    unstarted.Add(dropped);
                }
            }

            foreach (var (_, message) in messages.DrainPending())
            {
                LogDroppedTurn(logger, message);
            }

            // What this group keeps goes after what the group before it keeps, even when this one never got
            // to wait for it in a turn (stopped while its first turn waited).
            await AfterPredecessorAsync();
            await KeepDrawnAsync(unstarted, unsettled);
        }
    }

    // The group before this one on the conversation has ended: kept what it keeps, however it ended.
    private async Task AfterPredecessorAsync()
    {
        if (_context is not { Predecessor.IsCompleted: false } context)
        {
            return;
        }

        try
        {
            await context.Predecessor;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The group before this one on conversation {ConversationId} ended in error",
                agentKey.ConversationId);
        }
    }

    // What a stop drew and the group never ran is the person's, on their page: kept as a stopped turn with no
    // answer, in the order it came, and never run, since nothing may run after the stop. Anything else that
    // waited is dropped by the group's end, as it always was.
    private async Task KeepDrawnAsync(IReadOnlyList<AdmittedTurn> unstarted, IReadOnlyList<AdmittedTurn> unsettled)
    {
        var drawn = unsettled.Concat(unstarted).Where(DrawnAtStop).ToList();
        logger.LogDebug(
            "Group of conversation {ConversationId} ends: {Unsettled} unsettled, {Unstarted} unstarted, {Drawn} drawn at the stop, stopped {Stopped}",
            agentKey.ConversationId, unsettled.Count, unstarted.Count, drawn.Count, _stopped);
        unstarted.Except(drawn).ToList().ForEach(t => LogDroppedTurn(logger, t.Message));
        // A stopped turn the history decided nothing about and the page did not draw goes too, and says so:
        // its in-flight mark is cleared as any turn's end clears it, so nothing else would tell. A clear's
        // turn goes with the conversation it discards, which is what the clear was for.
        unsettled.Except(drawn).Where(_ => _stopped).ToList().ForEach(t => logger.LogWarning(
            "Group teardown dropped a stopped turn the history never kept for conversation {ConversationId} and agent {AgentId}",
            t.Message.ConversationId, t.Message.AgentId));
        if (drawn.Count == 0)
        {
            return;
        }

        // The group may have heard the stop before it took its first message, and so built nothing yet.
        if ((_state ?? await EstablishedToKeepAsync(drawn[0])) is not { } state)
        {
            LogDroppedTurns(drawn);
            return;
        }

        try
        {
            await state.Agent.KeepUnansweredAsync(state.Thread, [.. drawn.Select(PersonsMessageOf)], null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Keeping {Count} stopped message(s) failed for conversation {ConversationId} and agent {AgentId}",
                drawn.Count, agentKey.ConversationId, agentKey.AgentId);
        }
    }

    // A person's own message the stop's channel sent before its cancel and did not hand back: drawn on their
    // page. Never a fire, which is nobody's message there, nor Continue's ask, which is never drawn, nor a
    // reroll's message, which the conversation holds already; and never another channel's, which that cancel
    // says nothing about.
    private bool DrawnAtStop(AdmittedTurn turn) =>
        _drawnBefore is { } before && turn.Order < before && turn.Channel.ChannelId == _stoppedOn
        && turn.Message is { Origin: null, Continuation: false, RerunOf: null } && !IsReturned(turn);

    // The group built as its first turn would have built it, for nothing but to keep what that turn said; the
    // warmup it starts on the turn token, which the stop cancelled, is only observed.
    private async Task<GroupState?> EstablishedToKeepAsync(AdmittedTurn first)
    {
        try
        {
            var state = await EnsureEstablishedAsync(first);
            await ObserveAbandonedWarmupAsync();
            return state;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Building conversation {ConversationId} to keep its stopped message(s) failed",
                agentKey.ConversationId);
            return null;
        }
    }

    // A message of a turn nobody ran, as the turn would have built it, without what only a run needs.
    private static ChatMessage PersonsMessageOf(AdmittedTurn turn) =>
        PersonsMessage(turn.Message, [], turn.Identity, HouseholdChannels.HouseholdOf(turn.Channel).HouseholdId);

    // A setup that failed ends the group, so the next message opens a fresh one.
    private async Task EndFailedSetupAsync()
    {
        CancelOwnContext();
        await ObserveAbandonedWarmupAsync();
    }

    // A setup that exits before the deterministic wait on the warmup — the /cancel that
    // cancelled it, or an earlier stage failing — leaves the fire-and-forget warmup with no
    // one to observe it. Its cancellation is just the teardown arriving there too; anything
    // else is a real session failure that would otherwise die as an unobserved task exception.
    private async Task ObserveAbandonedWarmupAsync()
    {
        if (_state is null)
        {
            return;
        }

        try
        {
            await _state.Warmup;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (!_warmupSurfaced)
        {
            logger.LogError(ex,
                "Session warmup failed for conversation {ConversationId} and agent {AgentId}",
                agentKey.ConversationId, agentKey.AgentId);
        }
        catch (Exception)
        {
            // The turn already waited on this warmup, so its failure came out as the turn's
            // own setup failure and was logged there. Awaiting it again is only about not
            // leaving an unobserved task exception behind.
        }
    }

    private void LogDroppedTurns(IEnumerable<AdmittedTurn> dropped) =>
        dropped.ToList().ForEach(turn => LogDroppedTurn(logger, turn.Message));

    // A turn that could not be set up, its first message answered with `told` (or not at all, as a fire or a
    // channel told nothing is). Steers the channel drew are on the person's page, so they are kept, each
    // marked failed and then what was said, as a failed turn is kept, for a retry to take its place; and
    // the channel holds a place for every steer it drew until its key ends, so each one past the first,
    // which the answer did not end, is ended here, once, or the queue behind them would wait for good.
    private async Task EndUnsetUpAsync(IReadOnlyList<AdmittedTurn> together, string? told)
    {
        if (together[0].Message.Steer && told is not null && _state is { } state)
        {
            try
            {
                await state.Agent.KeepUnansweredAsync(
                    state.Thread, [.. together.Select(PersonsMessageOf)], told, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Keeping a turn that failed to set up failed for conversation {ConversationId}",
                    agentKey.ConversationId);
            }
        }

        foreach (var joined in together.Skip(1))
        {
            await EndTurnKeyAsync(joined);
        }
    }

    private async Task EndTurnKeyAsync(AdmittedTurn turn)
    {
        try
        {
            await turn.Channel.SendReplyAsync(new SendReplyParams
            {
                ConversationId = turn.Message.ConversationId,
                Content = string.Empty,
                ContentType = ReplyContentType.StreamComplete,
                IsComplete = true,
                TurnKey = turn.Message.TurnKey
            }, _groupCt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Ending a steer's turn on {ChannelId} failed", turn.Channel.ChannelId);
        }
    }

    internal static void LogDroppedTurn(ILogger logger, ChannelMessage message)
    {
        logger.LogWarning(
            "Group teardown dropped a queued turn for conversation {ConversationId} and agent {AgentId}",
            message.ConversationId, message.AgentId);
    }

    // Turn keys a channel answered a reply with as handed back by a stop (ReplyReceipt), recorded as the
    // cancel's are, before the conversation's next turn is taken.
    public void TurnsReturned(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            _returnedTurnKeys[key] = 0;
        }
    }

    // The steers a channel drew together at a turn's end (ReplyReceipt.SteeredTogether), in the order they
    // were steered, recorded before the conversation's next turn is taken: they go in as one turn.
    public void SteeredTogether(IReadOnlyList<string> keys)
    {
        if (keys.Count < 2)
        {
            return;
        }

        foreach (var key in keys)
        {
            _steeredTogether[key] = keys;
        }
    }

    private bool IsReturned(AdmittedTurn x) => x.Message.TurnKey is { } key && _returnedTurnKeys.ContainsKey(key);

    // The rest of the steers the channel drew together with this one, taken off the pending turns in the
    // order they arrive, which is the order they were steered. Each was sent before the turn they cut
    // ended, but the pump admits them on its own time, so one may not be here yet: it is waited for, and a
    // steer refused as it arrived says so (AdmittedTurn.Refused) rather than leave the wait hanging. Taking
    // stops at anything else, which runs after as it would have. A steer the channel handed back since is
    // dropped as any is. Answers the turn's messages, this one first.
    private async Task<List<AdmittedTurn>> SteeredWithAsync(AdmittedTurn first, ChannelReader<AdmittedTurn> pending)
    {
        List<AdmittedTurn> together = [first];
        if (!first.Message.Steer || first.Message.TurnKey is not { } key || !_steeredTogether.TryGetValue(key, out var keys))
        {
            return together;
        }

        keys.ToList().ForEach(k => _steeredTogether.TryRemove(k, out _));
        var awaited = keys.SkipWhile(k => k != key).Skip(1).ToHashSet();
        try
        {
            while (awaited.Count > 0
                   && await pending.WaitToReadAsync(_turnCt)
                   && pending.TryPeek(out var next)
                   && next.Message is { Steer: true, TurnKey: { } nextKey }
                   && awaited.Contains(nextKey)
                   && (next.Refused || next.Person == first.Person))
            {
                pending.TryRead(out _);
                awaited.Remove(nextKey);
                if (next.Refused)
                {
                    continue;
                }

                if (IsReturned(next))
                {
                    LogDroppedTurn(logger, next.Message);
                    continue;
                }

                together.Add(next);
            }
        }
        catch (OperationCanceledException) when (_turnCt.IsCancellationRequested)
        {
        }

        return together;
    }

    private async Task DispatchCommandsAndQueueTurnsAsync(
        IAsyncEnumerable<(IChannelConnection Channel, ChannelMessage Message)> messages,
        ChannelWriter<AdmittedTurn> writer,
        CancellationToken pumpCt)
    {
        try
        {
            await foreach (var x in messages.IgnoreCancellation(pumpCt))
            {
                switch (ChatCommandParser.Parse(x.Message.Content))
                {
                    case ChatCommand.Clear:
                        await ClearThreadAsync();
                        break;
                    case ChatCommand.Cancel:
                        _stopped = true;
                        // Before the cancel, which ends the turn that may be one of them.
                        foreach (var key in x.Message.ReturnedTurnKeys ?? [])
                        {
                            _returnedTurnKeys[key] = 0;
                        }

                        if (x.Message.ReturnedTurnKeys is not null && _drawnBefore is null)
                        {
                            _drawnBefore = _admitted;
                            _stoppedOn = x.Channel.ChannelId;
                        }

                        CancelOwnContext();
                        break;
                    default:
                        // TryWrite, not WriteAsync with the pump token: on an unbounded
                        // channel it always lands, so a message read just as teardown
                        // cancels the pump still reaches the pending queue, where the
                        // teardown drain names it instead of losing it to a cancelled write.
                        if (await AdmitAsync(x) is { } admitted
                            && !await RefusedForAnotherHouseholdsConversationAsync(admitted))
                        {
                            // Before it is queued: once queued it may already be the running turn, and
                            // a steer must never cut its own turn.
                            if (admitted.Message.Steer)
                            {
                                SteerRunningTurn(admitted);
                            }

                            writer.TryWrite(admitted with { Order = _admitted++ });
                        }
                        else if (x.Message is { Steer: true, TurnKey: not null })
                        {
                            writer.TryWrite(new AdmittedTurn(x.Channel, x.Message, null) { Refused = true });
                        }

                        break;
                }
            }

            writer.TryComplete();
        }
        catch (OperationCanceledException)
        {
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    // A steer cuts only the running turn of the person it is from, by the account each was verified for:
    // never another person's turn, a fire, a guest's, nor a worker's loop, whose run has a handle of its
    // own nobody signals. Otherwise it is just the next turn, which it is anyway.
    private void SteerRunningTurn(AdmittedTurn steer)
    {
        if (_running is { Person: { } person } running && steer.Person == person)
        {
            running.Steering.Steer();
        }
    }

    // Who a person's turn acts for is the accounts service's word, never the channel server's: the
    // assertion it arrived with must verify — signed by the accounts service, in date, for the channel
    // it came on, a person or the household's guest — and the principal's account is then the one it
    // named, whatever the channel put there (the channel's own name for the person stays). Checked
    // here, as the message arrives, and never again: a turn queued behind a long one must not be
    // refused for the minutes it waited, and once believed it acts for its person to its end.
    //
    // A fire, a login wake and a watch carry no assertion — nobody sent them at that moment. They act
    // for the person a delegation the agent signed names, when it holds for this very fire, and for
    // nobody otherwise.
    //
    // Either way the household is asked next whether it lets the message through (StandingRefusalAsync).
    //
    // On the group token, not the pump's: a /cancel arriving behind this message must not drop it
    // half-checked rather than through the teardown drain that names it.
    private async Task<AdmittedTurn?> AdmitAsync((IChannelConnection Channel, ChannelMessage Message) arrived)
    {
        var x = arrived with { Message = AppTurns.Believed(arrived.Channel, arrived.Message, logger) };
        // Before the fire path: the apps channel starts app turns alone, and a fire is never one, so a fire
        // sent there would otherwise run with the agent's persona, tools and memory.
        if (AppTurns.IsAppsEndpoint(x.Channel) && x.Message.AppTurn is null)
        {
            await RefuseAsync(x.Channel, x.Message, TurnAdmission.NotAnAppTurn);
            return null;
        }

        if (x.Message.Origin is not null)
        {
            return await AdmitFireAsync(x.Channel, x.Message);
        }

        switch (await PersonOfAsync(x.Channel, x.Message))
        {
            case TurnAdmission.Admitted { Identity.Account: null } when x.Message.AppTurn is not null:
                await RefuseAsync(x.Channel, x.Message, TurnAdmission.NotAPerson);
                return null;
            case TurnAdmission.Admitted { Identity: var identity }:
                if (await RefusedForAnotherHouseholdAsync(x.Channel, x.Message, [identity.TenantId]))
                {
                    return null;
                }

                if ((await StandingRefusalAsync([identity.TenantId], identity)
                     ?? await FeatureRefusalAsync(x.Channel.ChannelId, x.Message, identity.TenantId)) is { } refusal)
                {
                    await RefuseByStandingAsync(x.Channel, x.Message, refusal);
                    return null;
                }

                var named = x.Message.Principal ?? new Principal(x.Message.ChannelId, x.Message.Sender);
                return new AdmittedTurn(
                    x.Channel, x.Message with { Principal = named with { Account = identity.Account } }, identity);
            case TurnAdmission.Refused { Reason: var reason }:
                await RefuseAsync(x.Channel, x.Message, reason);
                return null;
            default:
                throw new InvalidOperationException("An assertion was neither admitted nor refused.");
        }
    }

    // Who a person's message is from (AppViewerCredential): its assertion, or, for a built app's ask during
    // `./check` alone, the agent's own call token for the apps server that ran it — AppTurns.Believed has
    // already dropped a token anywhere else.
    private Task<TurnAdmission> PersonOfAsync(IChannelConnection channel, ChannelMessage message) =>
        AppViewerCredential.VerifyAsync(message.Assertion, message.CheckCallToken, channel.ChannelId, assertions, checks, _groupCt);

    // Nothing the fire's server stamped on it is believed: the principal is the delegation's person,
    // channel, account and all, or there is none, and the turn acts for nobody. What it asks is checked
    // as it came, and only then framed with what its server reported beside it (FireReports).
    //
    // A fire of a suspended household starts nothing, whether a delegation stands behind it or not: the
    // household its server keeps the object under (HouseholdId, believed for this alone) is asked as well
    // as its person's. Nor does a disabled member's: as nobody it would still say its prompt, wherever it
    // delivers, on the home's agent. A fire naming no household and acting for nobody runs as it always did.
    private async Task<AdmittedTurn?> AdmitFireAsync(IChannelConnection channel, ChannelMessage fire)
    {
        var admission = delegations is null
            ? new FireAdmission.Undelegated(null)
            : await delegations.VerifyFireAsync(fire, _groupCt);
        var person = admission is FireAdmission.Delegated { Identity: var delegated } ? delegated : null;
        if (await RefusedForAnotherHouseholdAsync(channel, fire, [fire.HouseholdId, person?.TenantId]))
        {
            return null;
        }

        if (await StandingRefusalAsync(
                [fire.HouseholdId, person?.TenantId, HouseholdChannels.HouseholdOf(channel).HouseholdId], person) is { } refusal)
        {
            await RefuseByStandingAsync(channel, fire, refusal);
            return null;
        }

        var framed = fire with { Content = FireReports.Frame(fire.Content, fire.FireReport), FireReport = null };
        switch (admission)
        {
            case FireAdmission.Delegated { Identity: var identity }:
                return new AdmittedTurn(channel,
                    framed with { Principal = identity.Principal },
                    identity);
            case FireAdmission.Undelegated { Refusal: { } reason }:
                logger.LogWarning(
                    "A {Kind} fire on {ChannelId} for conversation {ConversationId} runs as nobody: its delegation was not believed ({Reason})",
                    fire.Origin!.Kind, channel.ChannelId, fire.ConversationId, reason);
                metricsPublisher.ForHousehold(HouseholdChannels.HouseholdOf(channel).HouseholdId).Publish(new ErrorEvent
                {
                    Service = "agent",
                    ErrorType = ChatMonitor.DelegationRefusedErrorType,
                    Message = $"A {fire.Origin.Kind} fire on {channel.ChannelId} for conversation {fire.ConversationId} runs as nobody: {reason}"
                });
                break;
        }

        return new AdmittedTurn(channel, framed with { Principal = null }, null);
    }

    // A household's own server is believed for that household alone: a message on its connection that
    // names another — a person's or the guest's assertion, a fire's delegation or the household its
    // server keeps the object under — is a server misbehaving or a token replayed, and is refused
    // before anything is built, named with both households. A connection serving every household (a
    // channel the deployment dials) has nothing to compare.
    private async Task<bool> RefusedForAnotherHouseholdAsync(
        IChannelConnection channel, ChannelMessage message, IReadOnlyList<string?> named)
    {
        if (HouseholdChannels.HouseholdOf(channel).HouseholdId is not { } own
            || named.FirstOrDefault(h => h is not null && h != own) is not { } claimed)
        {
            return false;
        }

        logger.LogWarning(
            "Refused a {What} on {ChannelId} for conversation {ConversationId}: it names household {Claimed}, but came through household {Household}'s own server",
            message.Origin is null ? "turn" : "fire", channel.ChannelId, message.ConversationId, claimed, own);
        metricsPublisher.ForHousehold(own).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.WrongHouseholdErrorType,
            Message = $"A message on household {own}'s {channel.ChannelId} for conversation {message.ConversationId} named household {claimed}"
        });
        if (message.Origin is null)
        {
            await AnswerRefusedAsync(channel, message, RefusedTurnAnswer);
        }

        return true;
    }

    // A conversation is one household's: the household of the first turn that named one, else the one
    // its topic records. A household's own server naming another household's conversation — live in this
    // group, or kept under its topic — is refused before it joins it or its history is read. A turn
    // naming no household (nobody, on a deployment channel) is not compared.
    private async Task<bool> RefusedForAnotherHouseholdsConversationAsync(AdmittedTurn x)
    {
        if (HouseholdChannels.HouseholdOfTurn(x.Message, x.Channel) is not { } household)
        {
            return false;
        }

        try
        {
            _household ??= await threadResolver.HouseholdOfAsync(agentKey, _groupCt) ?? household;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_groupCt.IsCancellationRequested)
        {
            // Whose conversation it is could not be read just now: never taken for granted, and never a
            // reason to end the group — refused as a standing that could not be read is.
            logger.LogWarning(ex, "Could not read which household conversation {ConversationId} is", x.Message.ConversationId);
            await RefuseByStandingAsync(x.Channel, x.Message, new StandingRefusal.Unchecked(household));
            return true;
        }

        if (_household == household)
        {
            return false;
        }

        logger.LogWarning(
            "Refused a message on {ChannelId}: conversation {ConversationId} is household {Holder}'s, and the message is household {Household}'s",
            x.Channel.ChannelId, x.Message.ConversationId, _household, household);
        metricsPublisher.ForHousehold(household).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.WrongHouseholdErrorType,
            Message = $"A message of household {household} on {x.Channel.ChannelId} named conversation {x.Message.ConversationId}, which is household {_household}'s"
        });
        if (x.Message.Origin is null)
        {
            await AnswerRefusedAsync(x.Channel, x.Message, RefusedTurnAnswer);
        }

        return true;
    }

    // The Sugary app is one of the household's features: turned off, its server is withheld from every
    // agent of the household, the estimator included, whose rules (never a dose among them) that server
    // serves — so the app's turns are refused rather than estimated without them. Asked for every
    // message, as a suspension is; the household's view is the one just read.
    //
    // A built app's ask needs the household's apps, and the agent that built the app among the household's
    // own agents — a person's registered agent of that id is not it — asked for every ask, so an agent
    // removed while the app's conversation is open answers it no more.
    private async Task<StandingRefusal?> FeatureRefusalAsync(string channelId, ChannelMessage message, string householdId)
    {
        if (households is null || householdId.Length == 0 || (channelId != ChannelIds.Sugary && message.AppTurn is null))
        {
            return null;
        }

        try
        {
            var household = await households.ForHouseholdAsync(householdId, _groupCt);
            return message.AppTurn is not null
                ? AppRefusal(household, message.AgentId ?? "", householdId)
                : household.Configuration?.Features.Sugary == false
                    ? new StandingRefusal.SugaryOff(householdId)
                    : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_groupCt.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read whether household {Household} lets {ChannelId} through", householdId, channelId);
            return new StandingRefusal.Unchecked(householdId);
        }
    }

    private static StandingRefusal? AppRefusal(HouseholdAgents household, string agentId, string householdId) =>
        household.Configuration?.Features.Apps != true
            ? new StandingRefusal.AppsOff(householdId)
            : household.Find(agentId) is null
                ? new StandingRefusal.AppAgentGone(householdId, agentId)
                : null;

    // Whether the households a message names let it through, and its person's whether it still lets the
    // agent act for them (HouseholdStanding), on the group token.
    private Task<StandingRefusal?> StandingRefusalAsync(IReadOnlyList<string?> householdIds, IdentityClaims? person) =>
        _standing.RefusalAsync(householdIds, person, _groupCt);

    // Who it was for was believed, so the errors feed names the household and why, and a person waiting
    // is told the way a failed turn ends; a fire has nobody waiting, so the feed is where it is said.
    // Nothing is built, recalled or minted.
    private async Task RefuseByStandingAsync(IChannelConnection channel, ChannelMessage message, StandingRefusal refusal)
    {
        var (errorType, why, answer) = refusal switch
        {
            StandingRefusal.Suspended =>
                (ChatMonitor.HouseholdSuspendedErrorType, $"household {refusal.HouseholdId} is suspended", SuspendedAnswer),
            StandingRefusal.Disabled { Account: var account } =>
                (ChatMonitor.AccountDisabledErrorType, $"account {account.UserId} is disabled", DisabledAnswer),
            StandingRefusal.SugaryOff =>
                (ChatMonitor.FeatureOffErrorType, $"household {refusal.HouseholdId} turned Sugary off", RefusalAnswers.SugaryOff),
            StandingRefusal.AppsOff =>
                (ChatMonitor.FeatureOffErrorType, $"household {refusal.HouseholdId} has no built apps", RefusalAnswers.AppsOff),
            StandingRefusal.AppAgentGone { AgentId: var agentId } =>
                (ChatMonitor.AgentNotFoundErrorType, $"household {refusal.HouseholdId} has no agent {agentId}",
                    RefusalAnswers.AgentGone(agentId)),
            _ => (ChatMonitor.StandingUnreadableErrorType,
                $"whether household {refusal.HouseholdId} lets it through could not be read", UncheckedAnswer)
        };
        var what = message.Origin is null ? "turn" : $"{message.Origin.Kind} fire";
        // A suspended household's crons keep firing until it is resumed, which is the operator's doing,
        // not a fault.
        logger.Log(refusal is StandingRefusal.Suspended or StandingRefusal.SugaryOff or StandingRefusal.AppsOff
                ? LogLevel.Information
                : LogLevel.Warning,
            "Refused a {What} on {ChannelId} for conversation {ConversationId}: {Why}",
            what, channel.ChannelId, message.ConversationId, why);
        metricsPublisher.ForHousehold(refusal.HouseholdId).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = errorType,
            Message = $"A {what} on {channel.ChannelId} for conversation {message.ConversationId} was refused: {why}"
        });

        if (message.Origin is null)
        {
            await AnswerRefusedAsync(channel, message, answer);
        }
    }

    // Reported where an operator looks, and answered on the channel the way a failed turn ends —
    // an error, then the end of the stream — so a browser, a satellite or a waiting app request is
    // not left waiting on a turn that will never run. Built here rather than by the reply dispatcher
    // because there is no turn: nothing ran, so nothing was timed or delivered anywhere else.
    private async Task RefuseAsync(IChannelConnection channel, ChannelMessage message, string reason)
    {
        logger.LogWarning(
            "Refused a turn on {ChannelId} for conversation {ConversationId}: its assertion was not believed ({Reason})",
            channel.ChannelId, message.ConversationId, reason);
        // Under the household whose own server sent it, if one did: nothing else about it is believed.
        metricsPublisher.ForHousehold(HouseholdChannels.HouseholdOf(channel).HouseholdId).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.AssertionRefusedErrorType,
            Message = $"A turn on {channel.ChannelId} for conversation {message.ConversationId} was refused: {reason}"
        });

        await AnswerRefusedAsync(channel, message, RefusedTurnAnswer);
    }

    // The same answer for a household that cannot pay, counted as that household's. A fire has nobody
    // waiting on it, so the errors feed is where it is told.
    private async Task RefuseWithoutKeyAsync(AdmittedTurn x, string householdId)
    {
        logger.LogWarning(
            "Refused a turn on {ChannelId} for conversation {ConversationId}: household {Household} has set no OpenRouter key",
            x.Channel.ChannelId, x.Message.ConversationId, householdId);
        metricsPublisher.ForHousehold(householdId).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.HouseholdWithoutKeyErrorType,
            Message = $"A turn on {x.Channel.ChannelId} for conversation {x.Message.ConversationId} was refused: " +
                      $"household {householdId} has set no OpenRouter key"
        });

        if (x.Message.Origin is null)
        {
            await AnswerRefusedAsync(x.Channel, x.Message, WithoutKeyAnswer);
        }
    }

    // Refused for an agent its household does not have, counted as that household's.
    private async Task RefuseWithoutAgentAsync(AdmittedTurn x, AgentNotFoundException refusal)
    {
        logger.LogWarning(
            "Refused a turn on {ChannelId} for conversation {ConversationId}: household {Household} has no agent {AgentId}",
            x.Channel.ChannelId, x.Message.ConversationId, refusal.HouseholdId ?? "home", refusal.AgentId);
        metricsPublisher.ForHousehold(refusal.HouseholdId).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.AgentNotFoundErrorType,
            Message = $"A turn on {x.Channel.ChannelId} for conversation {x.Message.ConversationId} named agent {refusal.AgentId}, which household {refusal.HouseholdId ?? "home"} does not have"
        });
        if (WithoutAgentAnswer(x, refusal) is { } answer)
        {
            await AnswerRefusedAsync(x.Channel, x.Message, answer);
        }
    }

    // A satellite is told nobody answers there, and a built app's ask names the agent it asked, since the
    // apps server waits on the turn; every other channel refuses as it always has.
    private static string? WithoutAgentAnswer(AdmittedTurn x, AgentNotFoundException refusal) =>
        x.Message.Origin is not null ? null
        : x.Message.AppTurn is not null ? RefusalAnswers.AgentGone(refusal.AgentId ?? "")
        : x.Channel.AttachOnly ? NoAgentHereAnswer
        : null;

    private async Task AnswerRefusedAsync(IChannelConnection channel, ChannelMessage message, string answer)
    {
        var turnKey = message.TurnKey ?? TurnKey.Mint();
        try
        {
            await channel.SendReplyAsync(new SendReplyParams
            {
                ConversationId = message.ConversationId,
                Content = answer,
                ContentType = ReplyContentType.Error,
                IsComplete = false,
                TurnKey = turnKey
            }, _groupCt);
            await channel.SendReplyAsync(new SendReplyParams
            {
                ConversationId = message.ConversationId,
                Content = string.Empty,
                ContentType = ReplyContentType.StreamComplete,
                IsComplete = true,
                TurnKey = turnKey
            }, _groupCt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Telling {ChannelId} its turn was refused failed", channel.ChannelId);
        }
    }

    // ClearAsync disposes the live context before it deletes the persisted state — that
    // order is load-bearing: a message arriving during a slow delete must open a fresh
    // group, not join this dying one. The cost is that a failed delete surfaces after the
    // group already completed, when the reader is exiting on the cancellation the dispose
    // raised and never observes a fault folded into the pending channel. So the failure is
    // named here, at the only site that still sees it: the live thread is gone, the
    // persisted one survived, and the cleared history returns on the next message.
    private void CancelOwnContext()
    {
        if (_context is not null)
        {
            threadResolver.Cancel(agentKey, _context);
        }
    }

    private async Task ClearThreadAsync()
    {
        try
        {
            await threadResolver.ClearAsync(agentKey);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Wiping persisted thread state failed for conversation {ConversationId} and agent {AgentId}; the cleared history returns on the next message",
                agentKey.ConversationId, agentKey.AgentId);
        }
    }

    // Resolve delivery targets BEFORE anything downstream, because the turn's whole
    // identity comes out of them. The delivery identity is the first delivery target's
    // conversation id, or the message's own when nothing resolved, and it is the id
    // everything the turn produces is filed under: the agent is built from it, chat
    // history restores under it, approvals route to it, and every event it publishes is
    // stamped with it. The rule is "name the conversation the reply actually landed in".
    // A schedule fire delivers into a minted WebChat conversation, so filing any of that
    // under the synthetic scheduling id would name a conversation nobody can open — and
    // for chat history it is worse than a label: WebChat reads history keyed on the
    // minted id and would see an empty conversation.
    //
    // The approval channel follows the same anchor, not the origin. Schedule
    // channels auto-approve silently, so binding approvals to the origin would hide tool
    // calls from the user in WebChat.
    //
    // These targets anchor the group; per-message reply delivery is resolved separately in
    // ResolveTurnTargetsAsync.
    //
    // None of it is built until the group has a turn to run. A chat command is never queued
    // and never answered, so a group whose messages are all commands — a /clear on a
    // conversation with no live group, routine after a restart — resolves no target, mints no
    // conversation, builds no agent, reads no thread and opens no MCP connection.
    private async Task<GroupState> EnsureEstablishedAsync(AdmittedTurn x)
    {
        if (_state is not null)
        {
            return _state;
        }

        // The household the verified identity names — the guest's too, who has no account — is the
        // one whose own servers the agent reaches.
        // A turn acting for nobody is still the household it came through or its fire names: a
        // download notice, a watch or a schedule whose delegation no longer holds is answered by that
        // household's own agent, never the home's.
        var tenantId = x.Identity is { TenantId.Length: > 0 } identity
            ? identity.TenantId
            : HouseholdChannels.HouseholdOfTurn(x.Message, x.Channel);
        // Resolving a message delivered elsewhere mints a conversation there, so an agent its household
        // no longer has is refused first: a removed agent's fire left an empty 'Scheduled task'
        // conversation saying a scheduled task ran.
        if (households is not null && x.Message.ReplyTo is { Count: > 0 }
            && await households.GetByIdAsync(x.Message.AgentId ?? "", tenantId, x.Message.Principal?.Account, _groupCt) is null)
        {
            throw new AgentNotFoundException(x.Message.AgentId, tenantId);
        }

        var targets = await targetResolver.ResolveAsync(x.Message, x.Channel, x.Identity, _groupCt);
        var (approvalChannel, deliveryKey) = targets.Count > 0
            ? (targets[0].Channel, new AgentKey(targets[0].ConversationId, x.Message.AgentId))
            : (x.Channel, agentKey);
        // Asked where the delivery anchors, and offered to the turn's person wherever else they are.
        var approvals = new ApprovalRelay(
            approvalChannel, channels.Serving(HouseholdChannels.HouseholdOfTurn(x.Message, x.Channel)), logger,
            TimeProvider.System, standing);
        // Built for the channel of the turn that opened the group, whose rules it keeps for the group's
        // life: a satellite's conversation is answered aloud by whichever agent serves it.
        var agent = _agent = await agentFactory.CreateAsync(
            deliveryKey, x.Message.Sender, x.Message.AgentId, approvals, x.Message.Principal?.Account, tenantId, _groupCt,
            x.Channel.ChannelId);
        var thread = await GetOrRestoreThread(agent, deliveryKey);

        // Start session warmup (MCP connections + tool discovery) without awaiting it yet, so
        // it overlaps the turn-start announce and memory recall. It is awaited deterministically
        // just before the first RunStreamingAsync, so it never outlives the agent and the order
        // of operations is well-defined.
        var warmup = WarmupFor(x.Message, agent, thread);

        return _state = new GroupState(
            x.Message, targets, deliveryKey, agent, thread, warmup, metricsPublisher.ForHousehold(tenantId),
            approvals, tenantId, x.Channel.ChannelId);
    }

    // An agent is built by a group's first turn and outlives it, so what an owner changes about it —
    // a feature turned off, its instructions, its name — would otherwise reach only conversations begun
    // afterwards. A later turn asks the agent first, and one the household no longer defines as it was
    // built is replaced the way the first turn built it, its history read back from the store. Turns of
    // a group run one at a time, so the agent replaced has nothing in flight.
    private async Task<GroupState> RebuildIfStaleAsync(GroupState state)
    {
        if (!await state.Agent.IsStaleAsync(_turnCt))
        {
            return state;
        }

        logger.LogInformation(
            "Agent {AgentId} of conversation {ConversationId} is built again: its household changed it since its last turn",
            agentKey.AgentId, agentKey.ConversationId);
        var stale = state.Agent;
        var anchor = state.AnchorMessage;
        var agent = _agent = await agentFactory.CreateAsync(
            state.DeliveryKey, anchor.Sender, anchor.AgentId, state.Approvals, anchor.Principal?.Account, state.TenantId,
            _groupCt, state.ChannelId);
        await stale.DisposeAsync();
        var thread = await GetOrRestoreThread(agent, state.DeliveryKey);
        _warmupSurfaced = false;
        return _state = state with { Agent = agent, Thread = thread, Warmup = WarmupFor(anchor, agent, thread) };
    }

    // A conversation an ask opened dials nothing ahead: each ask is offered only the servers it declares,
    // dialled as it runs, and a turn of another kind that joins it builds its session when it runs.
    private Task WarmupFor(ChannelMessage anchor, DisposableAgent agent, AgentSession thread) =>
        anchor.AppTurn is null ? agent.WarmupSessionAsync(thread, _turnCt) : Task.CompletedTask;

    // A turn's messages are x's alone, or the steers drawn together with it (SteeredWithAsync), x first: one
    // turn, set up by x, answered once under its key.
    private async Task<IAsyncEnumerable<TurnUpdate>> RunTurnAsync(
        AdmittedTurn x, IReadOnlyList<AdmittedTurn> messages, TurnSteering steering)
    {
        // The group before this one may still be keeping the turn its stop cut: this conversation goes on
        // from there, never from before it.
        if (_context is { Predecessor.IsCompleted: false } context)
        {
            await context.Predecessor.WaitAsync(_turnCt);
        }

        var state = _state is { } established ? await RebuildIfStaleAsync(established) : await EnsureEstablishedAsync(x);
        var targets = await ResolveTurnTargetsAsync(x, state);
        // FirstReply times the turn from the moment it starts to its first delivered reply
        // chunk: memory recall, the wait on session warmup and the turn-start announce for
        // agent-initiated messages. It is the turn's own window rather than the user's wall
        // clock — neither the queue wait behind a running turn nor establishing the group on
        // its first turn is measured, and per-turn target resolution (an in-memory routing
        // decision on every path; the minting resolution happened while establishing) opens
        // the window rather than sitting inside it, so the scope can carry the turn's own
        // anchor: the conversation this turn's reply actually lands in, which for a later
        // interactive turn is its own origin rather than the group's delivery key.
        var firstReply = state.Metrics.MeasureLatency(
            LatencyStage.FirstReply,
            targets.Count > 0 ? targets[0].ConversationId : agentKey.ConversationId);
        // A channel that has to recognise its own answer mints the key itself, before it dispatches
        // (voice does). Everything else arrives without one, and gets one here, so from this point
        // on every turn has a key whichever channel the message came from.
        var turn = new Turn(
            x.Message, targets, firstReply, x.Message.TurnKey ?? TurnKey.Mint(), state.Metrics, x.Identity,
            HouseholdChannels.HouseholdOf(x.Channel).HouseholdId);
        // Agent-initiated turns (downloads, schedules) land in conversations with no live
        // stream on the receiving channel; announce the turn so the channel can set one up
        // before reply chunks arrive.
        if (turn.Message.Origin is not null)
        {
            await targetResolver.AnnounceTurnStartAsync(turn.Targets, turn.Message, _turnCt);
        }
        // The skill preload is asked once, for the last message, which is the one the skills provider
        // takes it from; recall and extraction are each message's, as they would have been one by one.
        List<(ChatMessage Message, MemoryExtraction? Extraction)> built = [];
        foreach (var message in messages)
        {
            built.Add(await BuildUserMessageAsync(message.Message, turn, state, preload: ReferenceEquals(message, messages[^1])));
        }

        // From here a warmup failure is this turn's failure and is reported as one, so the
        // abandoned-warmup observer must not name it a second time.
        _warmupSurfaced = true;
        await state.Warmup;
        // After the warmup, because the mounts only exist once the session has been built. An
        // agent with no sandbox lands nothing and keeps the attachment as model context, which is
        // the whole feature for that agent.
        foreach (var (message, (userMessage, _)) in messages.Zip(built))
        {
            await LandAttachmentsAsync(message.Channel, message.Message, turn, state, userMessage);
        }

        return StreamAgentTurn(
            state, [.. built.Select(b => b.Message)], turn, [.. built.Select(b => b.Extraction).OfType<MemoryExtraction>()],
            [.. messages.Skip(1).Select(m => m.Message.TurnKey).OfType<string>()], steering);
    }

    private async Task LandAttachmentsAsync(
        IChannelConnection channel, ChannelMessage message, Turn turn, GroupState state, ChatMessage userMessage)
    {
        if (message.Attachments is not { Count: > 0 } attachments)
        {
            return;
        }

        var landed = await AttachmentLanding.LandAsync(
            new AttachmentLanding.Landing(
                state.Agent.GetFileSystemRegistry(state.Thread),
                attachments,
                // Fetched as the turn's own calls are signed, for the person it acts for.
                (id, ct) => channel.FetchAttachmentAsync(id, userMessage.GetConversationContext(), ct),
                state.DeliveryKey.ConversationId,
                // Each message's own: steers that went in together are one turn of several messages,
                // and files of one name sent with two of them must not land on each other.
                message.TurnKey ?? turn.TurnKey),
            logger,
            _turnCt);

        // Recorded on the message rather than written into its text: the model is told on the
        // way out, by the same step that puts the bytes back, so the transcript a person reads
        // never grows an internal path.
        userMessage.SetSandboxPaths(landed.Landed);

        // The other half of the same record. A file that could not be put there is named to the
        // model by the same step, so a turn that lost its files says so instead of planning
        // commands against paths that do not exist.
        userMessage.SetLandingFailures(landed.Failed);
    }

    // Deliver each message's reply to the channel that actually sent it. The group is keyed
    // only by (ConversationId, AgentId), so a later message from a different channel — e.g.
    // the user typing in WebChat inside a voice-started conversation — joins this same group.
    // The group anchors cover the initiating message and any ReplyTo fan-out (re-resolving
    // the latter would re-mint conversations); a subsequent plain interactive message is
    // routed back to its own origin instead of the opening channel.
    private async Task<IReadOnlyList<DeliveryTarget>> ResolveTurnTargetsAsync(AdmittedTurn x, GroupState state)
    {
        // The anchors belong to the turn they were resolved from — the group's first — and
        // that is answered by identity, not by counting messages.
        if (ReferenceEquals(x.Message, state.AnchorMessage))
        {
            return state.Targets;
        }

        // A later turn reusing the group targets minted nothing of its own, so the marker
        // is cleared: those conversations pre-exist this turn and the announce has to set
        // their streams up again.
        return x.Message.ReplyTo is { Count: > 0 }
            ? [.. state.Targets.Select(t => t with { Minted = false })]
            : await targetResolver.ResolveAsync(x.Message, x.Channel, x.Identity, _turnCt);
    }

    // What the person said, as the conversation keeps it: everything but what only a run asks for (the
    // skill preload, recall).
    private static ChatMessage PersonsMessage(
        ChannelMessage message, IReadOnlyList<DeliveryTarget> targets, IdentityClaims? identity, string? channelHouseholdId)
    {
        var userMessage = new ChatMessage(ChatRole.User, message.Content);
        userMessage.SetSenderId(message.Sender);
        userMessage.SetLocation(message.Location);
        userMessage.SetSatelliteId(message.SatelliteId);
        userMessage.SetDismissedAlert(message.DismissedAlert);
        userMessage.SetConfigPatch(message.ConfigPatch);

        // A reroll's message is the one the conversation ends on: it goes as itself, by its entry id.
        if (message.RerunOf is { } rerun)
        {
            userMessage.SetEntryId(rerun);
        }

        // Continue's ask is hidden: never drawn, counted or remembered.
        if (message.Continuation)
        {
            userMessage.MarkContinuation();
        }

        userMessage.SetResponseFormat(message.ResponseFormat);
        userMessage.SetAppTurn(message.AppTurn);
        // References only. The bytes rest wherever the channel keeps them and are put back on the
        // way to the model, so a history read costs the same whether or not files were sent
        // (ADR 0020). The channel id rides along because it names who still holds them.
        userMessage.SetAttachments(message.Attachments);
        userMessage.SetAttachmentChannelId(
            message.Attachments is { Count: > 0 } ? message.ChannelId : null);
        userMessage.SetAttachmentHouseholdId(
            message.Attachments is { Count: > 0 } ? channelHouseholdId : null);
        userMessage.SetTimestamp(DateTimeOffset.UtcNow);
        // Who the turn acts for rides on its context, which every call the turn makes carries: the
        // agent signs each one as this identity, a worker's included, for as long as the turn runs.
        userMessage.SetConversationContext(
            DeliveryTargetResolver.BuildConversationContext(message, targets) with { Identity = identity });
        return userMessage;
    }

    private async Task<(ChatMessage Message, MemoryExtraction? Extraction)> BuildUserMessageAsync(
        ChannelMessage message, Turn turn, GroupState state, bool preload)
    {
        var userMessage = PersonsMessage(message, turn.Targets, turn.Identity, turn.ChannelHouseholdId);
        // An app's ask is offered no skill, so no judge is paid to pick one.
        if (skillPreloader is not null && preload && message.AppTurn is null)
        {
            // Started here and awaited by nobody here: the judgment runs while recall makes its
            // own round trips, so a live turn pays nothing for it, and its deadline runs from
            // now rather than from when the skills provider looks. The pending result rides on
            // the message for the provider to take at insertion; a message nobody runs takes it
            // with it.
            SkillPreloadPending.Attach(userMessage, PreloadAsync(message, state));
        }

        if (memoryRecallHook is not null)
        {
            // The delivery identity again, not the message's own: recall stamps durable
            // provenance on any memory extracted from this turn, so the source it names
            // has to be a conversation that can still be opened. Whose memory it is comes from the
            // account the turn acts for, never from its sender, which is only the name a channel
            // shows: one person reaches one memory from every channel, and a turn with no account
            // reaches none.
            var extraction = await memoryRecallHook.EnrichAsync(
                userMessage, message.Principal?.Account, state.DeliveryKey.ConversationId, message.AgentId,
                state.Thread, _turnCt);

            // What a reroll's person said was extracted when they first said it; Continue's ask is nobody's.
            return (userMessage, message.RerunOf is null && !message.Continuation ? extraction : null);
        }

        return (userMessage, null);
    }

    // Never faults: a preloader that throws, or a history that cannot be read, is a turn with no
    // head start and nothing more. The judgment is against the conversation as persisted, and over
    // the skills the session offers — known once the warmup that dials their servers has ended.
    // While it has not, the same agent's last session says what they will be (SkillsOffered), so
    // the judgment overlaps the warmup instead of following it, and keeps only what this session
    // turns out to offer. A warmup that fails is that turn's failure, reported once by the turn —
    // not a preload error on top.
    private async Task<SkillPreload> PreloadAsync(ChannelMessage message, GroupState state)
    {
        var expected = state.Warmup.IsCompleted
            ? null
            : skillsOffered?.Last(state.DeliveryKey.AgentId, state.TenantId);
        if (expected is null && !await WarmedAsync(state))
        {
            return SkillPreload.NotAsked;
        }

        try
        {
            // Asked before the thread is read: the read is a whole conversation out of Redis that
            // the turn's first model call waits on, and it exists only to say which skills are
            // already loaded. With the feature off there is nothing to say it to.
            if (skillPreloader!.IsOff)
            {
                return SkillPreload.NotAsked;
            }

            var skills = expected ?? OfferedBy(state);
            if (skills.Count == 0)
            {
                return SkillPreload.NotAsked;
            }

            var history = await state.Agent.GetHistoryAsync(state.Thread, _turnCt);
            var preload = await skillPreloader.PreloadAsync(Request(message, skills, history, state), _turnCt);

            return expected is null
                ? preload
                : await WarmedAsync(state) ? Within(preload, OfferedBy(state)) : SkillPreload.NotAsked;
        }
        catch (Exception ex) when (!_turnCt.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Skill preload failed for conversation {ConversationId}", message.ConversationId);
            var failed = new SkillPreload(SkillPreloadOutcome.Error, []);
            state.Metrics.Publish(SkillPreloader.ToEvent(Request(message, [], [], state), failed));
            return failed;
        }
    }

    private static async Task<bool> WarmedAsync(GroupState state)
    {
        try
        {
            await state.Warmup;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Read off a warmed session only, and remembered for the agent's next group.
    private IReadOnlyList<PromptSkill> OfferedBy(GroupState state)
    {
        var skills = state.Agent.GetSkills(state.Thread);
        skillsOffered?.Remember(state.DeliveryKey.AgentId, state.TenantId, skills);
        return skills;
    }

    // A preload judged over the last session's skills, cut to what this one offers — and carrying
    // this session's own copy of each, which is the one the model will be told it has.
    private static SkillPreload Within(SkillPreload preload, IReadOnlyList<PromptSkill> offered)
    {
        var byName = offered.ToDictionary(s => s.Name);
        var kept = preload.Skills.Where(s => byName.ContainsKey(s.Name)).Select(s => byName[s.Name]).ToList();
        return kept.Count == 0 && preload.Skills.Count > 0
            ? SkillPreload.NotAsked
            : preload with { Skills = kept, Reads = [.. preload.Reads.Where(r => byName.ContainsKey(r.Skill))] };
    }

    private static SkillPreloadRequest Request(
        ChannelMessage message, IReadOnlyList<PromptSkill> skills, IReadOnlyList<ChatMessage> history, GroupState state) =>
        new(message.Content, skills, history)
        {
            // Paid as the turn is: by the household the agent was built for, on its key.
            Caller = new JudgmentCaller(
                message.ConfigPatch?.Model, message.Sender, message.AgentId, state.DeliveryKey.ConversationId)
            {
                Payer = state.Agent.Payer,
                UserId = message.Principal?.Account?.UserId
            },
            ChannelId = message.ChannelId,
            // The session's mounts: the reads a preloaded skill declares are made over them, the way
            // the model's own would be. They exist once the warmup has ended, which a judgment taken
            // during it may not have seen, so the reader waits for it rather than the request.
            Reader = async (path, ct) =>
            {
                await state.Warmup.WaitAsync(ct);
                return SkillPreloadReads.ReaderOver(state.Agent.GetFileSystemRegistry(state.Thread)) is { } read
                    ? await read(path, ct)
                    : null;
            }
        };

    // A turn of several steers answers under the first one's key, and ends every other one's with a stream
    // end of its own (`joined`), after its answer: the channel counts each steer it sent as a turn until
    // that key ends, so each ends once, whether the channel drew them together or not.
    private IAsyncEnumerable<TurnUpdate> StreamAgentTurn(
        GroupState state, IReadOnlyList<ChatMessage> userMessages, Turn turn, IReadOnlyList<MemoryExtraction> extractions,
        IReadOnlyList<string> joined, TurnSteering steering)
    {
        var stopwatch = Stopwatch.StartNew();
        var ct = _turnCt;
        var mocked = AppTurns.IsChecks(turn.Message) ? new MockedWrites() : null;
        return WithMockedWrites(
                state.Agent
                    .RunStreamingAsync(userMessages, state.Thread, new TurnRunOptions { Steering = steering, MockedWrites = mocked }, ct)
                    .WithErrorHandling(ct),
                mocked)
            .ToUpdateAiResponsePairs()
            .Append((new AgentResponseUpdate { Contents = [new StreamCompleteContent()] }, null))
            .OnCompletion(
                seed: false,
                fold: (faulted, pair) => faulted || pair.Item1.Contents.OfType<ErrorContent>().Any(),
                onCompletion: async (faulted, _) =>
                {
                    var error = faulted ? "Agent run reported an error" : null;
                    var evt = turn.Message.Origin is { Kind: MessageOriginKind.Schedule }
                        ? ScheduleExecutionEvent.FromMessage(
                            turn.Message, stopwatch.ElapsedMilliseconds, !faulted, error,
                            withPrompt: await IsHomeAsync(state.TenantId))
                        : null;
                    if (evt is not null)
                    {
                        state.Metrics.Publish(evt);
                    }

                    // What the person said is extracted once the turn worked: one refused for the
                    // household's key or credit would be extracted on that same key, and a failed
                    // turn's retry is extracted in its place.
                    if (!faulted)
                    {
                        foreach (var extraction in extractions)
                        {
                            await extraction(_groupCt);
                        }
                    }
                },
                ct)
            .Finally(() => threadResolver.EndTurnAsync(state.DeliveryKey))
            .Select(pair => new TurnUpdate(pair.Item1, turn))
            .Concat(joined
                .Select(key => new TurnUpdate(
                    new AgentResponseUpdate { Contents = [new StreamCompleteContent()] }, turn with { TurnKey = key }))
                .ToAsyncEnumerable());
    }

    // A check's ask says what it mocked as its calls return (a TurnDataContent of AppAsks.MockedWritesData, after the
    // update that carried their results), so a turn that then fails has said them before its error ends the wait on
    // it; whatever is left is said before the turn's end. Never a turn's history: these updates are the group's,
    // past the agent.
    private static async IAsyncEnumerable<AgentResponseUpdate> WithMockedWrites(
        IAsyncEnumerable<AgentResponseUpdate> updates, MockedWrites? mocked)
    {
        await foreach (var update in updates)
        {
            yield return update;
            if (Said(mocked) is { Count: > 0 } said)
            {
                yield return new AgentResponseUpdate { Contents = [new TurnDataContent(AppAsks.MockedWritesData(said))] };
            }
        }

        if (Said(mocked) is { Count: > 0 } left)
        {
            yield return new AgentResponseUpdate { Contents = [new TurnDataContent(AppAsks.MockedWritesData(left))] };
        }
    }

    // A check's ask's mocked calls as the apps channel reads them (AppWriteEntry.Of).
    private static IReadOnlyList<AppWriteEntry> Said(MockedWrites? mocked) =>
        mocked is null ? [] : [.. mocked.Drain().Select(AppWriteEntry.Of).OfType<AppWriteEntry>()];

    // Whether a household is the home, whose fires' prompts the operator's dashboard may show. One
    // that cannot be read is not: the prompt is left out rather than shown by mistake.
    private async Task<bool> IsHomeAsync(string? tenantId)
    {
        if (households is null)
        {
            return true;
        }

        try
        {
            // Not the turn's token: a turn given up on still records how long it ran.
            return (await households.ForHouseholdAsync(tenantId, CancellationToken.None)).Configuration is null or { IsHome: true };
        }
        catch (Exception)
        {
            return false;
        }
    }

    private ValueTask<AgentSession> GetOrRestoreThread(DisposableAgent agent, AgentKey deliveryKey)
    {
        return agent.DeserializeSessionAsync(
            JsonSerializer.SerializeToElement(deliveryKey.ToString()), null, _groupCt);
    }
}