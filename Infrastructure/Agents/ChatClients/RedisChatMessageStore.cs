using System.Runtime.CompilerServices;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Metrics.Enums;
using Domain.Metrics;
using Infrastructure.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

// The agent framework's history provider over the conversations kept in Redis: it reads the line as a turn
// starts and writes what the turn leaves as it ends. What that is, is TurnOnLine's.
public sealed class RedisChatMessageStore(
    IThreadStateStore store,
    IMetricsPublisher? metricsPublisher = null,
    string? conversationId = null,
    ILogger? logger = null,
    TimeProvider? time = null) : ChatHistoryProvider
{
    internal const string StateKey = "ChatHistoryProviderState";

    public static bool TryGetStateKey(AgentSession session, out string? stateKey)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.StateBag.TryGetValue<string>(StateKey, out var key) && !string.IsNullOrEmpty(key))
        {
            stateKey = key;
            return true;
        }
        stateKey = null;
        return false;
    }

    // Longer than a turn runs, approvals waited on included: it only frees a conversation whose agent
    // died mid-turn. A local model's turn is the long one: a single answer may be waited on for half an
    // hour (LemonadeChatClient.DefaultAnswerWithin), and one of many rounds ran for forty-seven minutes.
    private static readonly TimeSpan _turnInFlightExpiry = TimeSpan.FromHours(2);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly IMetricsPublisher _metricsPublisher = metricsPublisher ?? NoOpMetricsPublisher.Instance;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    // The turn a session is running, from its history read to its end. Weakly keyed, so a turn whose run failed
    // before it reached the model, which the framework never says ended, goes with its session.
    private readonly ConditionalWeakTable<AgentSession, UnderWay> _underWay = [];

    private sealed class UnderWay(TurnSteering handle)
    {
        public TurnSteering Handle => handle;

        public TurnOnLine? Turn { get; set; }
    }

    // A reply as it passes to its reader: what it streams is its turn's, so a turn that is stopped or fails keeps
    // what was said before that, of which the framework hands a history provider nothing. The handle is the
    // conversation group's, told how the turn ended.
    public async IAsyncEnumerable<AgentResponseUpdate> Keeping(
        AgentSession session, IAsyncEnumerable<AgentResponseUpdate> reply, TurnSteering? handle = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var underWay = new UnderWay(handle ?? new TurnSteering());
        _underWay.AddOrUpdate(session, underWay);
        await foreach (var update in reply.WithCancellation(ct))
        {
            underWay.Turn?.Stream(update);
            yield return update;
        }
    }

    // What the turn under way read, for the context providers that run after its history read: the framework hands
    // them the caller's messages alone, and the skills provider needs the history to know what is already loaded.
    public IReadOnlyList<ChatMessage> LastProvided(AgentSession? session) =>
        session is not null && _underWay.TryGetValue(session, out var underWay) ? underWay.Turn?.AsRead() ?? [] : [];

    // The conversation as the model reads it, for a caller that needs it before the turn runs. A
    // session with no key yet has no history, and asking must not mint one.
    public async Task<IReadOnlyList<ChatMessage>> ReadAsync(AgentSession session) =>
        TryGetStateKey(session, out var key) ? FailedTurns.LeftOut(await store.GetMessagesAsync(key!) ?? []) : [];

    public override IReadOnlyList<string> StateKeys => [StateKey];

    private static string ResolveRedisKey(AgentSession session)
    {
        if (TryGetStateKey(session, out var key))
        {
            return key!;
        }

        var newKey = Guid.NewGuid().ToString();
        session.StateBag.SetValue(StateKey, newKey);
        return newKey;
    }

    protected override async ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
        InvokingContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context.Session);
        var redisKey = ResolveRedisKey(context.Session);

        // Before the read: a rewrite made after it would be written over by this turn's append.
        await store.MarkTurnInFlightAsync(redisKey, _turnInFlightExpiry);
        var turn = new TurnOnLine(await store.GetMessagesAsync(redisKey) ?? [], [.. context.RequestMessages]);
        _underWay.GetValue(context.Session, _ => new UnderWay(new TurnSteering())).Turn = turn;
        return turn.AsRead();
    }

    // Overridden whole, not the base's StoreChatHistoryAsync: the base keeps nothing of a turn that failed.
    protected override async ValueTask InvokedCoreAsync(InvokedContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context.Session);
        if (!_underWay.TryGetValue(context.Session, out var underWay) || underWay.Turn is not { } turn)
        {
            throw new InvalidOperationException("A turn ended that never read its conversation.");
        }

        _underWay.Remove(context.Session);
        var ending = underWay.Handle.End(
            TurnEnding.Of(context.ResponseMessages, context.InvokeException, cancellationToken.IsCancellationRequested));
        var redisKey = ResolveRedisKey(context.Session);
        try
        {
            using var latency = _metricsPublisher.MeasureLatency(LatencyStage.HistoryStore, conversationId);

            // The request comes back with the history before it and what the context providers added after it.
            await KeepAsync(redisKey, turn, ending,
            [
                .. context.RequestMessages.Where(m =>
                    m.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.AIContextProvider)
            ]);
        }
        finally
        {
            await store.ClearTurnInFlightAsync(redisKey);
        }
    }

    // Messages no run took (the conversation group's: stopped before their turn started, or a turn that could
    // not be set up), at the end of the line wherever it moved to since: they are on the person's page all the
    // same. A conversation deleted meanwhile is the thread store's to refuse, and a cleared one the group's.
    public Task KeepUnansweredAsync(AgentSession session, IReadOnlyList<ChatMessage> messages, TurnEnding ending) =>
        KeepAsync(ResolveRedisKey(session), new TurnOnLine([], messages), ending, []);

    // Never on the turn's token: a stop cancels it, and nobody else keeps the turn once it ended here.
    private async Task KeepAsync(string redisKey, TurnOnLine turn, TurnEnding ending, IReadOnlyList<ChatMessage> added)
    {
        // The lock serializes concurrent same-conversation turns through the one-time
        // legacy migration in AppendMessagesAsync and preserves per-turn message ordering.
        await _lock.WaitAsync();
        try
        {
            switch (await TakenOffAsync(redisKey, turn, ending, added))
            {
                case TurnKept { Drop: var drop, Append: var append }:
                    await store.AppendMessagesAsync(redisKey, append);
                    logger?.LogDebug("Conversation {ConversationId} kept {Count} message(s) of a turn {Ending}, {Replaced} replaced",
                        conversationId, append.Count, ending.GetType().Name, drop);
                    break;
                // Said, since nothing else is: the person sees their stopped words vanish from the conversation.
                case TurnNotKept { Why: var why }:
                    logger?.LogInformation("A stopped turn of conversation {ConversationId} was not kept: {Why}",
                        conversationId, why);
                    break;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    // What the turn leaves, with what it replaces off the line already. A schedule may deliver between the look at
    // the line and the trim, which then takes nothing: the line is looked at again, and holds more than the turn
    // read, of which a turn never takes any.
    private async Task<TurnOutcome> TakenOffAsync(
        string redisKey, TurnOnLine turn, TurnEnding ending, IReadOnlyList<ChatMessage> added)
    {
        if (turn.LastRead is not { } last)
        {
            return turn.End(ending, added, [], _time.GetUtcNow());
        }

        TurnOutcome outcome;
        do
        {
            outcome = turn.End(ending, added, await store.GetMessagesFromAsync(redisKey, last), _time.GetUtcNow());
        } while (outcome is TurnKept { Drop: > 0 and var drop } && !await store.DropTailAsync(redisKey, drop, last + 1));

        return outcome;
    }
}