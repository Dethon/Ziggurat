namespace Domain.DTOs.Tunnel;

// A server's tunnel, on both of its ends. A server built on the hosting library binds it under its
// gate settings (MCP__TUNNEL__*): given a hub and a credential it opens its tunnel, and without them
// it is dialled at a URL as before. The relay reads the timings alone.
//
// The timings are one shared policy file (Domain/tunnel.json) rather than a block in each host's
// appsettings.json: every server built on the hosting library and the relay keep the same tunnel
// alive on the same schedule, and an operator tuning how fast a household's servers come back after
// a deploy edits one file.
public sealed record TunnelSettings
{
    public const string FileName = "tunnel.json";

    // Where the deployment's relay listens: `wss://<main host>/tunnel` through the proxy. Per
    // deployment, so the tenant kit sets it.
    public string Hub { get; init; } = "";

    // The credential the operator minted for this server, which the relay verifies on every open.
    // It is also what the server's /mcp asks for while tunnelled: the relay presents the credential it
    // was opened with, so no deployment holds a household server's secret.
    public string Credential { get; init; } = "";

    // The name the credential was minted for, which the tunnel claims.
    public string ServerName { get; init; } = "";

    // A certificate authority's certificate (a PEM file) the hub's certificate may chain to besides
    // the system's roots: a deployment served by a CA of its own — a smoke stack on Caddy's local CA
    // — is trusted only by a server told so. Empty trusts the system's roots alone, and the hub's
    // name must match its certificate either way. Per site, so the tenant kit sets it where needed.
    public string HubCertificateAuthority { get; init; } = "";

    // Both ends ping on this interval and give the tunnel up when a ping is not answered within the
    // timeout, so a dead link is noticed by the relay (the server goes offline) and by the server
    // (it reconnects) within the sum of the two.
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan KeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(20);

    // The first wait before reconnecting, doubled on each failed attempt up to the most, and back to
    // the first once a tunnel is admitted. A refused tunnel waits the most: its credential will not
    // start working by itself.
    public TimeSpan ReconnectAfter { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan ReconnectAtMost { get; init; } = TimeSpan.FromMinutes(1);

    // The newest protocol this end speaks (TunnelProtocol). Set to 1 it is an end from before protocol
    // 2, which is the way to turn resuming off for one server or for the whole deployment.
    public int Protocol { get; init; } = TunnelProtocol.Resumable;

    // How long each end of a protocol 2 tunnel waits, from when it notices that the connection dropped,
    // for the server to carry it on. The relay tells the server, so one number holds at both ends.
    public TimeSpan ResumeWait { get; init; } = TimeSpan.FromMinutes(1);

    // While it waits, the server tries from ReconnectAfter up to this: at ReconnectAtMost a network
    // that was back in time could still be too late.
    public TimeSpan ResumeRetryAtMost { get; init; } = TimeSpan.FromSeconds(5);

    // The relay's pings on a protocol 2 tunnel, in place of the two above. A channel's health check
    // gives up after 30 s, and one that failed on a silent connection before the relay had noticed it
    // would reconnect and lose whatever the channel was waiting on, so the relay notices first. A
    // protocol 1 tunnel gains nothing from being given up sooner, and its reader may be stopped by a
    // full stream. A server cannot know its relay's protocol before it connects, so it keeps to those.
    public TimeSpan ResumableKeepAlive { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan ResumableKeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(10);

    // The back-calls this server makes (BackCallProtocol's tags), each at a loopback port of its own
    // (MCP__TUNNEL__BACKCALLS__<tag>): whatever the server dials there goes over its tunnel to that
    // deployment service, so a client pointed at `http://127.0.0.1:<port>` — the accounts resolver,
    // the topic minter, the sandbox's FUSE daemon — reaches it with nothing changed but its address.
    // Per server, so the tenant kit sets them; a server names only the ones it makes, because a port
    // here is reachable by anything running beside the server, a sandbox command included.
    public Dictionary<string, int> BackCalls { get; init; } = [];

    public bool IsConfigured => Hub.Length > 0 && Credential.Length > 0 && ServerName.Length > 0;
}