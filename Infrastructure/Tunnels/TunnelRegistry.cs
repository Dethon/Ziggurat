using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Domain.DTOs.Tunnel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Infrastructure.Tunnels;

// A change to which household servers are connected: a tunnel opened, or one closed and why.
public abstract record TunnelChange(OpenTunnel Tunnel);

public sealed record TunnelOpened(OpenTunnel Tunnel) : TunnelChange(Tunnel);

// Why it closed: a credential refusal's reason (Revoked), Replaced by a newer opening of the same
// server, or the connection's end as its close described it.
public sealed record TunnelClosed(OpenTunnel Tunnel, string Reason) : TunnelChange(Tunnel);

// The tunnels open in this agent, at most one per household server. What the agent reaches a
// household's server through, and what a consumer that follows them (a channel connected while its
// tunnel is open, a turn reconciling its tools) reads: Find for one server now, Open for all of them,
// WatchAsync for every change from here on.
//
// A server opening a tunnel while one of its is still registered replaces it: the old one is closed
// as Replaced and leaves first, so a watcher always sees the old generation go before the new one
// arrives. A reconnecting server whose dead socket had not timed out yet is the ordinary case.
public sealed class TunnelRegistry(ILogger<TunnelRegistry>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<TunnelRegistry>.Instance;
    private readonly Lock _lock = new();
    private readonly List<Admission> _admissions = [];
    private readonly Dictionary<(string TenantId, string ServerName), OpenTunnel> _open = [];
    private readonly List<Channel<TunnelChange>> _watchers = [];
    private long _generation;

    public IReadOnlyList<OpenTunnel> Open
    {
        get
        {
            lock (_lock)
            {
                return [.. _open.Values];
            }
        }
    }

    // Whether the server of that opening has opened a newer one since: what a call bound to a closed
    // opening says, so a turn that waited across a reconnect is told the server is back.
    public Func<bool> ReopenedSince(OpenTunnel tunnel) =>
        () => Find(tunnel.TenantId, tunnel.ServerName) is { } now && now.Generation > tunnel.Generation;

    // A household's server of that name, while its tunnel is connected: what anything that would start
    // something asks, so no caller checks again. A paused tunnel is not there to start anything on, as
    // one that is on its way out is not, whereas what is already going through it waits (OpenTunnel).
    public OpenTunnel? Find(string tenantId, string serverName)
    {
        lock (_lock)
        {
            return _open.GetValueOrDefault((tenantId, serverName)) is { IsConnected: true } open ? open : null;
        }
    }

    // What the agent's own requests to a listener of one household's server go through: every
    // connection a stream of that household's tunnel of that name under the tag — so a reopened one is
    // used at once and another household's of the same name never is. Nothing is presented: the listener
    // is not the server's /mcp. Its pooled connections belong to the one tunnel they were opened on, and
    // every request asks the registry first: a tunnel taken out of it (revoked, suspended, replaced) still
    // carries bytes until its close reaches the server, and no request may ride it in that moment.
    public HttpMessageHandler StreamsTo(string tenantId, string serverName, string tag) =>
        new CurrentTunnelStreams(() => Find(tenantId, serverName), serverName, tag);

    // Where a request that names no household goes: a browse page's link, a timer's ring. In this phase
    // the only household with servers is the home one, so such a request is for the home household's
    // server of that name — the opening the accounts service called home when it verified its
    // credential (OpenTunnel.Home), as a channel endpoint named by server name is. Another household's
    // server of the same name is never a fallback.
    //
    // It has its edge in plain sight: once a second household runs servers (4b), the request must name
    // its household. The web search server already knows it where a link is minted — web_login's call
    // token carries the person's account — and the timers server where a timer is created.
    public OpenTunnel? FindHome(string serverName)
    {
        lock (_lock)
        {
            return _open.Values.FirstOrDefault(t => t.IsHome(serverName) && t.IsConnected);
        }
    }

    // Every tunnel open when asked, as an opening, then every change as it happens, until the token is
    // cancelled. Nothing is missed between the two: the openings and the subscription are taken together.
    public async IAsyncEnumerable<TunnelChange> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var changes = Channel.CreateUnbounded<TunnelChange>(new UnboundedChannelOptions { SingleReader = true });
        lock (_lock)
        {
            foreach (var tunnel in _open.Values)
            {
                changes.Writer.TryWrite(new TunnelOpened(tunnel));
            }

            _watchers.Add(changes);
        }

        try
        {
            await foreach (var change in changes.Reader.ReadAllAsync(ct))
            {
                yield return change;
            }
        }
        finally
        {
            lock (_lock)
            {
                _watchers.Remove(changes);
            }
        }
    }

    // Begun before the accounts service is asked about a server's credential, and ended once its tunnel
    // is registered or carried on, or is not going to be.
    //
    // A revocation or a suspension is announced once, to close what is open then. A server whose
    // credential was answered for just before has nothing open yet, so what is announced while it is
    // being admitted is kept for it, and is asked in the same step that registers its tunnel: every
    // announcement finds either the tunnel or its admission.
    internal Admission BeginAdmission()
    {
        var admission = new Admission(this);
        lock (_lock)
        {
            _admissions.Add(admission);
        }

        return admission;
    }

    // Whether anything has been announced that a server being admitted now has still to be asked about.
    internal bool AnAdmissionHasEnded
    {
        get
        {
            lock (_lock)
            {
                return _admissions.Any(a => a.Heard.Count > 0);
            }
        }
    }

    internal sealed class Admission(TunnelRegistry registry) : IDisposable
    {
        internal List<(TunnelCredentialRefusal Why, Func<TunnelCredentialVerified, bool> Ended)> Heard { get; } = [];

        // Why this credential may open nothing after all, or null while it may.
        internal TunnelCredentialRefusal? Refuses(TunnelCredentialVerified credential)
        {
            lock (registry._lock)
            {
                return Heard.Where(h => h.Ended(credential)).Select(h => (TunnelCredentialRefusal?)h.Why).FirstOrDefault();
            }
        }

        public void Dispose()
        {
            lock (registry._lock)
            {
                registry._admissions.Remove(this);
            }
        }
    }

    internal Task RevokedAsync(string credentialId) =>
        EndAsync(
            TunnelCredentialRefusal.Revoked, t => t.CredentialId == credentialId, c => c.CredentialId == credentialId);

    internal Task SuspendedAsync(string tenantId) =>
        EndAsync(TunnelCredentialRefusal.Suspended, t => t.TenantId == tenantId, c => c.TenantId == tenantId);

    // The accounts service has just refused this very credential, which may be the first the relay hears
    // of it. Only what it opened itself is closed: whoever else is refused says nothing about a tunnel,
    // and a credential that is another server's is as good as it was.
    internal Task RefusedAsync(string presented, TunnelCredentialRefusal why) =>
        why is TunnelCredentialRefusal.AnotherServer
            ? Task.CompletedTask
            : EndAsync(why, t => t.WasOpenedWith(presented), _ => false);

    // Taken out of the registry first, so nothing reaches the server through it while its close is on
    // the way, whether or not it has a connection to send one on.
    private async Task EndAsync(
        TunnelCredentialRefusal why, Func<OpenTunnel, bool> which, Func<TunnelCredentialVerified, bool> admitting)
    {
        List<OpenTunnel> ended;
        lock (_lock)
        {
            _admissions.ForEach(a => a.Heard.Add((why, admitting)));
            ended = [.. _open.Values.Where(which)];
            ended.ForEach(t => Remove(t, why.ToString()));
        }

        await Task.WhenAll(ended.Select(tunnel =>
        {
            _logger.LogWarning(
                "Closing the tunnel of {ServerName} for household {TenantId}: its credential is {Reason}",
                tunnel.ServerName, tunnel.TenantId, why);
            return tunnel.CloseAsync(WebSocketCloseStatus.PolicyViolation, why.ToString());
        }));
    }

    internal long NextGeneration() => Interlocked.Increment(ref _generation);

    // Registers a tunnel, and says which it replaces, if a tunnel of the same server was still
    // registered. Or, where its credential has ended since its admission began, says why and does not.
    internal TunnelCredentialRefusal? Add(
        OpenTunnel tunnel, TunnelCredentialVerified credential, Admission admission, out OpenTunnel? replaced)
    {
        lock (_lock)
        {
            replaced = null;
            if (admission.Refuses(credential) is { } why)
            {
                return why;
            }

            _admissions.Remove(admission);
            var key = (tunnel.TenantId, tunnel.ServerName);
            replaced = _open.GetValueOrDefault(key);
            if (replaced is not null)
            {
                Publish(new TunnelClosed(replaced, TunnelProtocol.Replaced));
            }

            _open[key] = tunnel;
            Publish(new TunnelOpened(tunnel));
            return null;
        }
    }

    // Removes this very tunnel, never a newer one of the same server; the first reason given is the one
    // a watcher is told.
    internal void Remove(OpenTunnel tunnel, string reason)
    {
        lock (_lock)
        {
            var key = (tunnel.TenantId, tunnel.ServerName);
            if (_open.GetValueOrDefault(key) == tunnel)
            {
                _open.Remove(key);
                Publish(new TunnelClosed(tunnel, reason));
            }
        }
    }

    // The opening this id carries on, paused or not: the relay may not have noticed that it dropped.
    internal OpenTunnel? CarriedOnBy(string id)
    {
        lock (_lock)
        {
            return _open.Values.FirstOrDefault(t => t.IsCarriedOnBy(id));
        }
    }

    private void Publish(TunnelChange change) =>
        _watchers.ForEach(watcher => watcher.Writer.TryWrite(change));
}