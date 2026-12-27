using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Skills;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// Everything one conversation and one agent own for the length of the group: the pending-turn queue, the
// command dispatch, the delivery anchors, the agent, the restored thread and the session warmup.
//   ConversationGroup.cs            the turn loop and its teardown
//   ConversationGroup.Pump.cs       commands, admission into the queue, steering
//   ConversationGroup.Admission.cs  who a message acts for, and whether its household lets it through
//   ConversationGroup.Establish.cs  building (and rebuilding) the agent and thread
//   ConversationGroup.Turn.cs       running one turn
//   ConversationGroup.SkillPreload.cs  the skill judgment that overlaps the warmup
//   ConversationGroup.Teardown.cs   what a stopped or failed group keeps, answers and drops
internal sealed partial class ConversationGroup(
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
    // Asked per message whether its household is suspended; none suspends nobody.
    IAgentDefinitionProvider? households,
    ILogger logger,
    // What each agent's sessions last offered, so a first turn judges its preload without waiting out the
    // warmup. None means every first turn waits.
    ISkillsOffered? skillsOffered = null,
    // A built app's check's call token, believed on an app turn alone. None believes no check.
    CheckCallVerifier? checks = null) : IAsyncDisposable
{
    internal const string SuspendedAnswer = RefusalAnswers.Suspended;
    internal const string RefusedTurnAnswer = RefusalAnswers.NotVerified;
    internal const string DisabledAnswer = RefusalAnswers.Disabled;
    internal const string UncheckedAnswer = RefusalAnswers.Unchecked;
    internal const string WithoutKeyAnswer = RefusalAnswers.WithoutKey;

    // Ends with the monitor, not a turn. Minting delivery targets and restoring the thread run on it, so a
    // /cancel mid-establish lets them finish rather than leave a conversation minted and unknown, or a
    // half-read thread; the warmup runs on the turn token, so the turn is still dropped.
    private CancellationToken _groupCt;

    // The group token linked with the thread context's, so a /cancel or /clear ends the turns.
    private CancellationToken _turnCt;

    private GroupState? _state;

    private readonly HouseholdStanding _standing = new(households, standing, logger);
    private readonly TurnRefusals _refusals = new(metricsPublisher, logger);

    private ChatThreadContext? _context;

    // Set once a turn has waited on the warmup, so its failure was already reported as that turn's.
    private bool _warmupSurfaced;

    // Held from creation, not from establishment, so a failure between the two still disposes it.
    private DisposableAgent? _agent;

    // The household this conversation is, once a turn named one or its topic said.
    private string? _household;

    // A turn the group has taken: the message as the agent believes it, and the identity that verified it,
    // which the turn acts for to its end. Null identity: a fire no delegation stands behind.
    private sealed record AdmittedTurn(IChannelConnection Channel, ChannelMessage Message, IdentityClaims? Identity)
    {
        // The account the turn acts for, a person's own or a fire's by its delegation; none for a fire
        // nobody vouched for or the guest.
        public Account? Person => Identity?.Account;

        // A steer refused as it arrived, queued only so a turn gathering steers stops waiting for it. Never run.
        public bool Refused { get; init; }

        // What it is told in place of running, where its household or its feature turned it down as it arrived. It is
        // kept and told in its turn, as any answer is: behind the turn still running, and not once a stop handed it back.
        public string? Refusal { get; init; }

        // Its place in the order the pump admitted the group's turns.
        public long Order { get; init; }
    }

    // Set before the turn starts setting up, so a steer during its recall or warmup still cuts it.
    private sealed record RunningTurn(Account? Person, TurnSteering Steering);

    private volatile RunningTurn? _running;

    // Where the turn being set up is shown, once that is known (EndWhereShownAsync). The turn loop's alone.
    private IReadOnlyList<DeliveryTarget> _shownOn = [];

    // Turn keys a stop handed back to their senders, kept for the group's life: such a turn keeps nothing.
    private readonly ConcurrentDictionary<string, byte> _returnedTurnKeys = new();

    // Steers a channel drew together where the turn they cut ended (ReplyReceipt.SteeredTogether), by each
    // key: whichever is taken first runs as one turn with the rest.
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _steeredTogether = new();

    // The channel whose stop (/cancel) ended the group; none where a clear did, which discards the conversation whole.
    // Pump-only until the group ends, as the two below are.
    private IChannelConnection? _stoppedBy;

    // How many turns the pump admitted, and, once a stop's cancel named what it handed back, how many it had
    // admitted by then. Such a channel sends nothing after its cancel but a new
    // stream's, so a person's message from before it that it does not name was drawn on their page and is
    // kept as stopped (KeepDrawnAsync). A cancel without ReturnedTurnKeys keeps nothing.
    private long _admitted;
    private long? _drawnBefore;

    private sealed record GroupState(
        ChannelMessage AnchorMessage,
        IReadOnlyList<DeliveryTarget> Targets,
        AgentKey DeliveryKey,
        DisposableAgent Agent,
        AgentSession Thread,
        Task Warmup,
        // Names the household the agent was built for: its turns' cost is that household's.
        IMetricsPublisher Metrics,
        // What the agent was built with, so a stale one is rebuilt the same way.
        ApprovalRelay Approvals,
        string? TenantId,
        string ChannelId,
        bool AsksItsPerson);

    public async IAsyncEnumerable<TurnUpdate> RunAsync(
        IAsyncGrouping<AgentKey, (IChannelConnection Channel, ChannelMessage Message)> messages,
        Action onGroupComplete,
        [EnumeratorCancellation] CancellationToken ct)
    {
        _groupCt = ct;

        // Before any message is read: a command finding no live context would leave this group running
        // against one resolved after it.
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

    // Every step throws on a shutdown race or a /cancel that replaced the context while starting. Thrown out
    // of RunAsync, the monitor's stream merge would swallow it and leave the grouping uncompleted, queueing
    // every later message into a group nobody reads; completing it lets the next message open a fresh one.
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

    // One turn at a time per group key (the message's ConversationId, AgentId). ToolApprovalChatClient's
    // approved-tool set and OpenRouterChatClient's reasoning and cost queues are unsynchronised and rely on
    // it; reintroducing concurrency here breaks all three. The key is the message's own conversation, so a
    // schedule fire and a person typing in the conversation it delivers into are two groups running
    // concurrently; each builds its own agent and client stack.
    //
    // Commands do not queue: /cancel is the stop button and must reach the resolver while the turn runs;
    // /clear must stop the running turn writing into the thread it discards. Messages are read in a
    // separate loop (the pump) to keep commands immediate and turns sequential.
    private async IAsyncEnumerable<TurnUpdate> RunTurnsSequentiallyAsync(
        IAsyncGrouping<AgentKey, (IChannelConnection Channel, ChannelMessage Message)> messages)
    {
        var pending = Channel.CreateUnbounded<AdmittedTurn>();
        // Stopped on the way out, or a turn that throws would wait for a message stream with no reason to end.
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(_turnCt);
        var reader = DispatchCommandsAndQueueTurnsAsync(messages, pending.Writer, pumpCts.Token);

        // By hand, not await foreach: the pump folds its own faults into the channel, and one thrown out of
        // an await foreach would escape both per-turn catches into the monitor's merge. It ends the group
        // like a failed setup instead.
        var queue = pending.Reader.ReadAllAsync(_turnCt).IgnoreCancellation(_turnCt).GetAsyncEnumerator();

        // Turns the group ended before running, and turns a stop ended before they reached the history:
        // kept as stopped if the stop drew them (KeepDrawnAsync), else dropped.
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

                // The reader still hands over buffered items after the token fired.
                if (_turnCt.IsCancellationRequested)
                {
                    unstarted.Add(x);
                    break;
                }

                // Handed back by a stop at the last turn's end: its words are in its sender's composer.
                if (IsReturned(x))
                {
                    LogDroppedTurn(logger, x.Message);
                    continue;
                }

                if (x.Refusal is { } refusal)
                {
                    await RefuseAsync([x], refusal);
                    continue;
                }

                // Gathered before it is the running turn, so no message of the turn can cut the turn it is in.
                var together = await SteeredWithAsync(x, pending.Reader);
                if (_turnCt.IsCancellationRequested)
                {
                    unstarted.AddRange(together);
                    break;
                }

                var steering = new TurnSteering(() => LetGoOf(x));
                _running = new RunningTurn(x.Person, steering);
                _shownOn = [];
                IAsyncEnumerable<TurnUpdate> turn;
                try
                {
                    turn = await RunTurnAsync(x, together, steering);
                }
                catch (OperationCanceledException) when (_turnCt.IsCancellationRequested)
                {
                    // A /cancel or /clear mid-setup already completed the group. The filter tells it from an
                    // HttpClient timeout while establishing (on the group token), which must end the group below.
                    await EndWhereShownAsync(x);
                    await ObserveAbandonedWarmupAsync();
                    unstarted.AddRange(together);
                    break;
                }
                catch (HouseholdWithoutKeyException ex)
                {
                    // Ends as a failed setup, so the next message is built afresh once a key is set.
                    await RefuseAsync(together, _refusals.WithoutKey(x.Channel, x.Message, ex.HouseholdId));
                    await EndWhereShownAsync(x);
                    await EndFailedSetupAsync();
                    break;
                }
                catch (AgentNotFoundException ex)
                {
                    // Ends as a failed setup, so the agent answers once an owner adds it.
                    await RefuseAsync(together, _refusals.WithoutAgent(x.Channel, x.Message, ex));
                    await EndWhereShownAsync(x);
                    await EndFailedSetupAsync();
                    break;
                }
                catch (Exception ex)
                {
                    // Thrown out of here it would be swallowed by the monitor's merge, leaving the group
                    // registered and unread until restart. The person is told, as a failed turn is.
                    logger.LogError(ex,
                        "Turn setup failed for conversation {ConversationId} and agent {AgentId}; ending the group",
                        agentKey.ConversationId, agentKey.AgentId);
                    await RefuseAsync(together, RefusalAnswers.SetupFailed);
                    await EndWhereShownAsync(x);
                    await EndFailedSetupAsync();
                    break;
                }

                await foreach (var update in turn.IgnoreCancellation(_turnCt))
                {
                    yield return update;
                }

                _running = null;
                logger.LogDebug(
                    "Turn of conversation {ConversationId} ended: cancelled {Cancelled}, stopped {Stopped}, by the history {Ending}",
                    agentKey.ConversationId, _turnCt.IsCancellationRequested, _stoppedBy is not null,
                    steering.Ending?.GetType().Name ?? "never reached");

                if (_turnCt.IsCancellationRequested && steering.Ending is null)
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
                // Ended only after the group before it, so a group waiting on this one waits on all before it.
                await PredecessorEnded;
                _context?.End();
                await SettleStopAsync();
            }
        }

        async Task tearDownAsync()
        {
            _running = null;
            await queue.DisposeAsync();
            await pumpCts.CancelAsync();
            await reader;
            // Dropping what waited is the decided semantics of the group's end; dropping it silently is not,
            // so each is named. What the pump never read goes to a fresh group as the context's end completes
            // the grouping; the pump is done, so these two drains cover everything.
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

            // What this group keeps goes after what the group before it keeps.
            await PredecessorEnded;
            await KeepDrawnAsync(unstarted, unsettled);
        }
    }

    // The group before this one on the conversation has ended and kept what it keeps.
    private Task PredecessorEnded => _context?.Predecessor?.Ended ?? Task.CompletedTask;
}