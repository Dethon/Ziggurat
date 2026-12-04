using Domain.Tools.Web;

namespace Infrastructure.Clients.Browser;

// Handing out ref numbers, and routing a ref back to the tab that stamped it.
public partial class BrowserSessionManager
{
    // The lease holds the session's stamping lock across the page script, since the count is known only
    // after it ran: two stamps peeking the same start would reissue every number the slower one writes. A
    // stamp naming its tab records its range in the session's registry, which routes each ref back.
    internal async Task<RefStampLease> BeginStampAsync(
        string sessionId, RefNamespace ns, BrowserTab? tab = null, CancellationToken ct = default)
    {
        var session = _sessions.GetValueOrDefault(sessionId)
            ?? throw new InvalidOperationException($"Session '{sessionId}' not found");
        await session.Counters.StampLock(ns).WaitAsync(ct);
        return new RefStampLease(session, ns, tab);
    }

    internal sealed class RefStampLease : IDisposable
    {
        private BrowserSession? _session;
        private readonly RefNamespace _namespace;
        private readonly BrowserTab? _tab;

        internal RefStampLease(BrowserSession session, RefNamespace ns, BrowserTab? tab)
        {
            _session = session;
            _namespace = ns;
            _tab = tab;
            Start = session.Counters.Next(ns);
        }

        public int Start { get; }

        // supersede: a restamp replaced every number the tab held. An additive pass leaves earlier ranges
        // routing (web-browsing.md).
        public void Commit(int count, bool supersede = true)
        {
            if (_session is not { } session)
            {
                return;
            }

            session.Counters.Advance(_namespace, Start + count);
            if (_tab is not null && count > 0)
            {
                session.RegisterRange(_namespace, Start, Start + count - 1, _tab, supersede);
            }
            else if (_tab is not null && supersede)
            {
                // A restamp that found nothing still wiped the old stamps off the document.
                session.SupersedeRangesOf(_namespace, _tab);
            }
        }

        public void Dispose() =>
            Interlocked.Exchange(ref _session, null)?.Counters.StampLock(_namespace).Release();
    }

    // An Active range whose tab is still in the pool routes; anything else names its recovery.
    private RefRouting RouteRef(string sessionId, string refString)
    {
        var session = _sessions.GetValueOrDefault(sessionId);
        if (session is null)
        {
            return new RefRouting.NoSession();
        }

        var parsed = ParseRef(refString);
        if (parsed is not var (ns, number))
        {
            return new RefRouting.Unknown();
        }

        return session.Route(ns, number);
    }

    private static (RefNamespace Ns, int Number)? ParseRef(string refString)
    {
        // The shape predicates accept any digit run: past int.MaxValue is an unknown ref, not an exception.
        if (ElementRef.IsElementRef(refString)
            && int.TryParse(refString[ElementRef.Prefix.Length..], out var element))
        {
            return (RefNamespace.Element, element);
        }

        if (ImageRef.IsImageRef(refString)
            && int.TryParse(refString[ImageRef.Prefix.Length..], out var image))
        {
            return (RefNamespace.Image, image);
        }

        return null;
    }
}