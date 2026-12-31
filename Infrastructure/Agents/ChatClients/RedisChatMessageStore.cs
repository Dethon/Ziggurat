using System.Runtime.CompilerServices;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Metrics.Enums;
using Domain.Extensions;
using Domain.Metrics;
using Infrastructure.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

// The agent framework's history provider over the conversations kept in Redis: it reads the line as a turn
// starts and writes what the turn leaves as it ends. What that is, is TurnOnLine's. Turns: where the turns of this
// process are found as they run. MainChat: the key of the main chat's history, where the conversation is a side chat.
public sealed class RedisChatMessageStore(
    IThreadStateStore store,
    IMetricsPublisher? metricsPublisher = null,
    string? conversationId = null,
    ILogger? logger = null,
    TimeProvider? time = null,
    TurnsUnderWay? turns = null,
    string? mainChat = null) : ChatHistoryProvider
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

    // Longer than a turn runs, approvals waited on included, and one that carries a worker on through its
    // pauses (SubAgentRunTool) runs for hours: past it the conversation could be rewritten under the turn. An
    // agent that died mid-turn is no reason for less, since the next one clears the mark as it starts
    // (LostTurns); this frees only what that could not, and lasts as long as the turn's journal does.
    private static readonly TimeSpan _turnInFlightExpiry = TimeSpan.FromDays(1);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly IMetricsPublisher _metricsPublisher = metricsPublisher ?? NoOpMetricsPublisher.Instance;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TurnsUnderWay _turns = turns ?? new TurnsUnderWay();

    // The turn a session is running, to its end. Weakly keyed, so one nobody says ended (stopped on its way to the
    // model) goes with its session.
    private readonly ConditionalWeakTable<AgentSession, UnderWay> _underWay = [];

    private sealed class UnderWay(TurnSteering handle)
    {
        public TurnSteering Handle => handle;

        public TurnOnLine? Turn { get; set; }
    }

    // A reply as it passes to its reader: what it streams is its turn's, so a turn that is stopped or fails keeps
    // what was said before that, of which the framework hands a history provider nothing. The handle is the
    // conversation group's, told how the turn ended. The request is the reply's own, kept where the reply fails
    // with the framework never having told how (Unended).
    public async IAsyncEnumerable<AgentResponseUpdate> Keeping(
        AgentSession session, IReadOnlyList<ChatMessage> request, IAsyncEnumerable<AgentResponseUpdate> reply,
        TurnSteering? handle = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var underWay = new UnderWay(handle ?? new TurnSteering());
        _underWay.AddOrUpdate(session, underWay);
        await using var updates = reply.GetAsyncEnumerator(ct);
        try
        {
            while (await nextAsync())
            {
                if (underWay.Turn is { } running)
                {
                    running.Stream(updates.Current);
                    await _turns.WentOnAsync(ResolveRedisKey(session), running);
                }

                yield return updates.Current;
            }
        }
        finally
        {
            // However it ended, and after it was kept: until then a side chat finds it here alone.
            if (underWay.Turn is { } turn)
            {
                await _turns.EndAsync(ResolveRedisKey(session), turn);
            }
        }

        async Task<bool> nextAsync()
        {
            try
            {
                return await updates.MoveNextAsync();
            }
            catch (Exception failure) when (!ct.IsCancellationRequested && Unended(session, underWay))
            {
                await KeepFailedAsync(session, request, underWay, failure);
                throw;
            }
        }
    }

    // Failed on its way to the model: setting up its session or its model, before the history was read, or in another
    // context provider after that, where the framework never tells a history provider that the turn ended.
    private bool Unended(AgentSession session, UnderWay turn) =>
        _underWay.TryGetValue(session, out var underWay) && ReferenceEquals(underWay, turn);

    private async Task KeepFailedAsync(
        AgentSession session, IReadOnlyList<ChatMessage> request, UnderWay underWay, Exception failure)
    {
        _underWay.Remove(session);
        try
        {
            var turn = underWay.Turn
                       ?? new TurnOnLine(await store.GetMessagesAsync(ResolveRedisKey(session)) ?? [], request);
            await EndAsync(session, underWay.Handle, turn, TurnEnding.Of(reply: null, failure, stopped: false), []);
        }
        catch (Exception ex)
        {
            // The person is told what their turn failed of, not that it was not kept.
            logger?.LogWarning(ex, "A turn of conversation {ConversationId} that failed was not kept", conversationId);
        }
    }

    // What the turn under way read, for the context providers that run after its history read: the framework hands
    // them the caller's messages alone, and the skills provider needs the history to know what is already loaded.
    public IReadOnlyList<ChatMessage> LastProvided(AgentSession? session) =>
        session is not null && _underWay.TryGetValue(session, out var underWay) ? underWay.Turn?.AsRead() ?? [] : [];

    // What a context provider put after the turn's request, which the framework tells the history of as the turn ends.
    public void Added(AgentSession? session, IReadOnlyList<ChatMessage> messages)
    {
        if (session is not null && _underWay.TryGetValue(session, out var underWay))
        {
            underWay.Turn?.Add(messages);
        }
    }

    // The conversation as the model reads it, for a caller that needs it before the turn runs. A
    // session with no key yet has no history, and asking must not mint one.
    public async Task<IReadOnlyList<ChatMessage>> ReadAsync(AgentSession session) =>
        TryGetStateKey(session, out var key) ? FailedTurns.LeftOut(await store.GetMessagesAsync(key!) ?? []) : [];

    // The same with the turn under way, which the store holds nothing of until it ends: what the turn's own tools look back
    // into (ConversationFileSystem).
    public async Task<IReadOnlyList<ChatMessage>> ReadSoFarAsync(AgentSession session) =>
        _underWay.TryGetValue(session, out var underWay) && underWay.Turn is { } turn
            ? turn.AsReadSoFar()
            : await ReadAsync(session);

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
        IReadOnlyList<ChatMessage> line = await store.GetMessagesAsync(redisKey) ?? [];
        IReadOnlyList<ChatMessage> request = [.. context.RequestMessages];
        var turn = new TurnOnLine(line, request, await CaughtUpAsync(line, request));
        _underWay.GetValue(context.Session, _ => new UnderWay(new TurnSteering())).Turn = turn;
        await _turns.BeginAsync(redisKey, turn);
        return turn.AsRead();
    }

    // What a side chat's turn reads of the main chat ahead of its message, which is told the rest. Nothing where its
    // sender no longer reads that one, nor for a turn that asks nothing new: a Continue goes on from the words the line
    // ends on, and /compact asks for a summary of it.
    private async Task<IReadOnlyList<ChatMessage>> CaughtUpAsync(
        IReadOnlyList<ChatMessage> line, IReadOnlyList<ChatMessage> request)
    {
        if (mainChat is null
            || request.LastOrDefault(m => m.Role == ChatRole.User) is not { } asked
            || asked.GetSideChat() is not { ReadsMain: true }
            || asked.IsContinuation() || asked.IsCompaction())
        {
            return [];
        }

        // Before the line (SideChatLine.CatchUp).
        var running = _turns.Of(mainChat)?.SoFar();
        var since = SideChatLine.CatchUp(line, await store.GetMessagesAsync(mainChat) ?? [], running);
        asked.SetSideChat(since.Note);
        return since.Messages;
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

        // The request comes back with the history before it and what the context providers added after it.
        await EndAsync(context.Session, underWay.Handle, turn,
            TurnEnding.Of(context.ResponseMessages, context.InvokeException, cancellationToken.IsCancellationRequested),
            [
                .. context.RequestMessages.Where(m =>
                    m.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.AIContextProvider)
            ]);
    }

    private async Task EndAsync(
        AgentSession session, TurnSteering handle, TurnOnLine turn, TurnEnding how, IReadOnlyList<ChatMessage> added)
    {
        var ending = handle.End(how);
        var redisKey = ResolveRedisKey(session);
        try
        {
            using var latency = _metricsPublisher.MeasureLatency(LatencyStage.HistoryStore, conversationId);
            await KeepAsync(redisKey, turn, ending, added);
        }
        finally
        {
            await store.ClearTurnInFlightAsync(redisKey);
        }
    }

    // Never on the turn's token: a stop cancels it, and nobody else keeps the turn once it ended here.
    private async Task KeepAsync(string redisKey, TurnOnLine turn, TurnEnding ending, IReadOnlyList<ChatMessage> added)
    {
        // The lock serializes concurrent same-conversation turns through the one-time
        // legacy migration in AppendMessagesAsync and preserves per-turn message ordering.
        await _lock.WaitAsync();
        try
        {
            switch (await store.KeepTurnAsync(redisKey, turn, ending, added, _time.GetUtcNow()))
            {
                case TurnKept { Drop: var drop, Append: var append }:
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
}