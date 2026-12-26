namespace Infrastructure.Clients.Browser;

// Whether an issued run of ref numbers still resolves. A Closed one outlives its tab, so the refusal can
// name the page to browse again.
internal enum RefRangeState
{
    Active,
    Superseded,
    Closed
}

// Which tab a ref belongs to, or the wall it hits: TabOutcome's walls, before a tab is locked.
internal abstract record RefRouting
{
    public sealed record NoSession : RefRouting;

    public sealed record Routed(BrowserTab Tab) : RefRouting;

    public sealed record Superseded(string Url, string? CurrentUrl = null) : RefRouting;

    public sealed record Closed(string Url, bool Hung) : RefRouting;

    public sealed record Unknown : RefRouting;
}

public enum RefNamespace
{
    Element,
    Image
}

// One monotonic counter per ref namespace, from 1. Each has its own stamping lock: one across both would
// deadlock a caller stamping images while it still holds an element lease.
internal class SessionRefCounters
{
    private readonly int[] _next = [1, 1];
    private readonly SemaphoreSlim[] _stampLocks = [new(1, 1), new(1, 1)];

    internal SemaphoreSlim StampLock(RefNamespace ns) => _stampLocks[(int)ns];

    internal int Next(RefNamespace ns) => _next[(int)ns];

    internal void Advance(RefNamespace ns, int to) =>
        _next[(int)ns] = Math.Max(_next[(int)ns], to);
}