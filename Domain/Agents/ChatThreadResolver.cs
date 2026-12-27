using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Microsoft.Extensions.AI;

namespace Domain.Agents;

public sealed class ChatThreadResolver(IThreadStateStore? threadStateStore = null) : IDisposable
{
    private readonly ConcurrentDictionary<AgentKey, ChatThreadContext> _contexts = [];

    // A context let go of (Cancel, ClearAsync) whose group has not ended yet, by its key: the next one resolved
    // under that key waits for it. Gone once it ended.
    private readonly ConcurrentDictionary<AgentKey, ChatThreadContext> _ending = [];
    private readonly Lock _lock = new();
    private int _isDisposed;

    public IEnumerable<AgentKey> AgentKeys => _contexts.Keys;

    // The workspace a group's fire works in where it is not its own conversation's: the one its
    // schedule or watch was written in (ConversationContext.WorkspaceOf).
    private readonly ConcurrentDictionary<AgentKey, ConversationRef> _workingIn = [];

    // A context under the key has finished ending: its group is done and nothing of it still runs.
    public event Action<AgentKey>? Ended;

    public void WorkingIn(AgentKey key, ConversationRef workspace) => _workingIn[key] = workspace;

    // Whether anything of the conversation is alive in this process: a group under its id, one
    // stopped and still ending, or a fire at work in its workspace. What a sandbox keeps of it is in
    // use while so. Matched by the conversation alone, since a group opened by a message naming no
    // agent is keyed without one.
    public bool IsLive(ConversationRef conversation) =>
        _contexts.Keys.Concat(_ending.Keys).Any(live => live.ConversationId == conversation.ConversationId)
        || _workingIn.Values.Contains(conversation);

    // The household a conversation's topic records, where the agent keeps one over it (an id shaped as a
    // topic's, ConversationIdentity): a conversation is that household's, and no other household's
    // server may join it or have its history read. None for a conversation no topic holds.
    public async Task<string?> HouseholdOfAsync(AgentKey key, CancellationToken ct)
    {
        if (threadStateStore is null || ConversationIdentity.Parse(key.ConversationId) is not { } id)
        {
            return null;
        }

        var topic = await threadStateStore.GetTopicByChatIdAndThreadIdAsync(
            key.AgentId ?? "default", id.ChatId, id.ThreadId, ct);
        return topic?.TenantId;
    }

    public ChatThreadContext Resolve(AgentKey key)
    {
        ObjectDisposedException.ThrowIf(_isDisposed != 0, this);
        lock (_lock)
        {
            if (_contexts.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var context = new ChatThreadContext
            {
                Predecessor = _ending.GetValueOrDefault(key)
            };
            _contexts[key] = context;
            return context;
        }
    }

    // Addressed at the context the caller resolved, never at "whatever is under this key now".
    // A conversation group torn down by a /cancel can still be inside its establish path when
    // it fails, and by then the next message has opened a fresh group with a fresh context
    // under the same key. Disposing that one would kill the successor's turn and drop the
    // user's new message, so a stale caller is a no-op.
    public void Cancel(AgentKey key, ChatThreadContext expected)
    {
        if (_isDisposed != 0)
        {
            return;
        }

        lock (_lock)
        {
            if (!_contexts.TryGetValue(key, out var context) || !ReferenceEquals(context, expected))
            {
                return;
            }

            _contexts.Remove(key, out _);
            Ending(key, expected);
        }

        // Outside the lock: disposing runs the group's completion callback.
        expected.Dispose();
    }

    // Called under _lock, with the context just taken out, so a context resolved after it waits for it.
    private void Ending(AgentKey key, ChatThreadContext context)
    {
        _ending[key] = context;
        _ = context.Ended.ContinueWith(
            _ =>
            {
                _ending.TryRemove(new KeyValuePair<AgentKey, ChatThreadContext>(key, context));
                // Only where no successor took the key meanwhile: its fire is still at work there.
                if (!_contexts.ContainsKey(key))
                {
                    _workingIn.TryRemove(key, out ConversationRef? _);
                }

                Ended?.Invoke(key);
            },
            TaskScheduler.Default);
    }

    // A person's messages no run took, stopped before their turn started or refused one: on the line as a turn that
    // ended so is. No agent is asked, since none may be there to ask. One deleted meanwhile is the store's to refuse.
    public async Task KeepUnansweredAsync(AgentKey key, IReadOnlyList<ChatMessage> messages, TurnEnding ending)
    {
        if (threadStateStore is null)
        {
            return;
        }

        var line = key.ToString();
        await threadStateStore.KeepTurnAsync(
            line, new TurnOnLine(await threadStateStore.GetMessagesAsync(line) ?? [], messages), ending, [], DateTimeOffset.UtcNow);
    }

    // The turn on the conversation is over, however it ended: a rewrite may be made again. The history
    // store clears the mark as it keeps a turn; this covers a turn whose reply was let go of unread.
    public async Task EndTurnAsync(AgentKey key)
    {
        if (threadStateStore is null)
        {
            return;
        }

        try
        {
            await threadStateStore.ClearTurnInFlightAsync(key.ToString());
        }
        catch (Exception)
        {
            // The mark expires by itself; a store that cannot be reached now only delays rewrites.
        }
    }

    public async Task ClearAsync(AgentKey key)
    {
        if (_isDisposed != 0)
        {
            return;
        }

        // The delete does not depend on finding a live context. A /cancel arriving just before
        // the /clear already removed and disposed it, and a /clear on a conversation with no live
        // group is routine after a restart; in both cases the user asked for the history to be
        // gone. The store delete is one idempotent key delete, so doing it either way costs a
        // round trip and never leaves the cleared history behind.
        ChatThreadContext? context;
        lock (_lock)
        {
            if (_contexts.Remove(key, out context))
            {
                Ending(key, context);
            }

            // Told before the store forgets it and before the turn is stopped, whose teardown asks.
            _ending.GetValueOrDefault(key)?.Cleared();
        }

        context?.Dispose();

        if (threadStateStore is not null)
        {
            await threadStateStore.ClearAsync(key);
        }
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _isDisposed, 1, 0) != 0)
        {
            return;
        }

        lock (_lock)
        {
            foreach (var context in _contexts.Values)
            {
                context.Dispose();
            }
        }

        _contexts.Clear();
    }
}