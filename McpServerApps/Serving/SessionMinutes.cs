namespace McpServerApps.Serving;

// At most so many of one kind of request an app session a minute, so one broken loop, which is one session,
// cannot flood what each request reaches. A fixed minute per session, counted from its first request;
// minutes run out are let go as others arrive. In memory, as the sessions themselves are. Each kind holds
// its own count (a page's error reports, its writes), so spending one spends nothing of the other; past is what
// a request over it is answered.
public sealed class SessionMinutes(TimeProvider clock, int limit, OriginAnswer past)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset Start, int Count)> _minutes = new(StringComparer.Ordinal);

    public OriginAnswer Past => past;

    // Counts the request when it is within this session's minute; past the limit, counts nothing.
    public bool Admitted(string session)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            foreach (var ended in _minutes.Where(m => now - m.Value.Start >= TimeSpan.FromMinutes(1)).Select(m => m.Key).ToList())
            {
                _minutes.Remove(ended);
            }

            var (start, count) = _minutes.GetValueOrDefault(session, (now, 0));
            if (count >= limit)
            {
                return false;
            }

            _minutes[session] = (start, count + 1);
            return true;
        }
    }
}