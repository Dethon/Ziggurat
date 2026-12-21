using System.Collections.Immutable;
using Domain.DTOs.WebChat;

namespace WebChat.Client.State.Usage;

// What the hub last said a conversation has cost and reads as; none for one nothing was asked of.
public record ConversationUsageRead(string TopicId, ConversationUsage? Usage) : IAction;

public sealed record UsageState(ImmutableDictionary<string, ConversationUsage> ByTopic)
{
    public static UsageState Initial => new(ImmutableDictionary<string, ConversationUsage>.Empty);
}

// Each conversation's usage as the hub last answered it (ConversationUsageEffect), by topic: kept for
// the ones opened before, so going back to one shows what it had until the hub answers again.
public sealed class UsageStore : IDisposable
{
    private readonly Store<UsageState> _store;

    public UsageStore(Dispatcher dispatcher)
    {
        _store = new Store<UsageState>(UsageState.Initial);
        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public UsageState State => _store.State;
    public IObservable<UsageState> StateObservable => _store.StateObservable;
    public void Dispose() => _store.Dispose();

    private static UsageState Reduce(UsageState state, IAction action) => action switch
    {
        ConversationUsageRead { TopicId: var topicId, Usage: { } usage }
            when state.ByTopic.GetValueOrDefault(topicId) != usage =>
            state with { ByTopic = state.ByTopic.SetItem(topicId, usage) },
        ConversationUsageRead { TopicId: var topicId, Usage: null } when state.ByTopic.ContainsKey(topicId) =>
            state with { ByTopic = state.ByTopic.Remove(topicId) },
        _ => state
    };
}