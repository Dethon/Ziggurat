using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

// What recent sends were answered, by who sent them and the id their page sent them under. A connection that
// drops as a send is answered leaves its page not knowing whether it was taken: it asks again under the same id
// and is answered the same, so a message is taken once. In memory: a restart forgets them (user's decision,
// 2026-12-27).
public sealed class RecentSends(TimeProvider time)
{
    // Well past the seconds a page asks again for.
    private static readonly TimeSpan _keptFor = TimeSpan.FromMinutes(5);

    private readonly Dictionary<(Account By, string SentAs), Asked> _asked = [];
    private readonly Lock _lock = new();

    // One that faulted answered nothing, and is taken afresh when asked again.
    public Task<SendReceipt> OnceAsync(Account by, string sentAs, Func<Task<SendReceipt>> take)
    {
        Asked asked;
        lock (_lock)
        {
            var now = time.GetUtcNow();
            _asked.Where(kept => kept.Value.IsOver && now - kept.Value.At > _keptFor)
                .Select(kept => kept.Key)
                .ToList()
                .ForEach(key => _asked.Remove(key));

            if (!_asked.TryGetValue((by, sentAs), out asked!) || asked.Faulted)
            {
                _asked[(by, sentAs)] = asked = new Asked(now, new Lazy<Task<SendReceipt>>(take));
            }
        }

        return asked.Answer.Value;
    }

    // Lazy, so the send is made outside the lock and by one of those asking.
    private sealed record Asked(DateTimeOffset At, Lazy<Task<SendReceipt>> Answer)
    {
        public bool IsOver => Answer is { IsValueCreated: true, Value.IsCompleted: true };

        public bool Faulted => IsOver && !Answer.Value.IsCompletedSuccessfully;
    }
}