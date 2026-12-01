using System.Net.WebSockets;
using System.Security.Cryptography;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Domain.DTOs.Tunnel;
using Domain.Metrics;
using Domain.Security;
using Domain.Security.Signing;
using Infrastructure.Clients.Accounts;
using Mcp.Hosting.Tunnel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Tunnels;

// The deployment's end of every tunnel. A household's server opens a WebSocket here presenting its
// credential and the name it claims; the accounts service is asked whose server that credential
// opens a tunnel for, on every open. A refused tunnel is closed with the reason, logged and reported
// on the errors feed; an admitted one is told who it is and the agent's keys, registered, and kept
// for as long as its connection lives.
//
// Nothing a server sends is believed about who it is: the household, the name and the synthetic
// address all come from the verified credential, and the server is told them.
public sealed class TunnelRelay(
    TunnelRegistry registry,
    TunnelCredentialClient accounts,
    SigningKeyStore keys,
    TunnelSettings settings,
    IMetricsPublisher metrics,
    TimeProvider clock,
    ILogger<TunnelRelay> logger,
    IHostApplicationLifetime? lifetime = null,
    BackCallGateway? backCalls = null)
{
    public const string RefusedErrorType = "TunnelRefused";

    // A test that walks a tunnel's waits hands the relay its clock under this key.
    public const string ClockKey = "tunnel-relay";

    // How long a server that says it is carrying a tunnel on is given to say which.
    private static readonly TimeSpan _askWithin = TimeSpan.FromSeconds(10);

    public async Task AcceptAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var presented = SharedSecret.Bearer(context.Request.Headers.Authorization.ToString()) ?? "";
        var claimed = context.Request.Headers[TunnelProtocol.ServerHeader].ToString();
        var protocol = Agreed(context.Request.Headers[TunnelProtocol.ProtocolHeader].ToString());
        var resumable = protocol >= TunnelProtocol.Resumable;
        var ct = context.RequestAborted;
        using var webSocket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            KeepAliveInterval = resumable ? settings.ResumableKeepAlive : settings.KeepAlive,
            KeepAliveTimeout = resumable ? settings.ResumableKeepAliveTimeout : settings.KeepAliveTimeout
        });

        var socket = new TunnelSocket(webSocket);

        // Before the accounts service is asked: whatever ends this credential from here on is heard.
        using var admission = registry.BeginAdmission();
        switch (await VerifyAsync(presented, claimed, ct))
        {
            case TunnelVerdict.Opens { Credential: var credential }:
                var resumes = resumable && context.Request.Headers[TunnelProtocol.ResumeHeader] == "1";
                if (!resumes || !await ResumeAsync(socket, credential, admission, ct))
                {
                    await OpenAsync(socket, credential, presented, resumable, admission, ct);
                }

                break;
            case TunnelVerdict.Refused { Reason: var reason, TenantId: var household }:
                await registry.RefusedAsync(presented, reason);
                await RefuseAsync(socket, claimed, reason, household);
                break;
            default:
                await socket.RefuseAsync(WebSocketCloseStatus.InternalServerError, TunnelProtocol.Unverified);
                break;
        }
    }

    // The newest protocol both ends speak. A server from before the second says nothing.
    private int Agreed(string offered) =>
        int.TryParse(offered, out var newest)
            ? Math.Clamp(newest, TunnelProtocol.Plain, Math.Clamp(settings.Protocol, TunnelProtocol.Plain, TunnelProtocol.Resumable))
            : TunnelProtocol.Plain;

    // Carries a dropped tunnel on over this socket until the socket ends. False when there is none to
    // carry on for this credential, and the socket opens a new one instead.
    //
    // The credential is verified already, as every open's is: what the server says next is believed no
    // further than finding the opening, which has to be one that very credential was admitted on.
    //
    // That it was verified is only true of the moment it was asked, and the server has taken its time
    // since. A tunnel whose credential ended meanwhile has been closed and is not carried on, and what
    // the socket would open in its place is asked again as it is registered (OpenAsync).
    private async Task<bool> ResumeAsync(
        TunnelSocket socket, TunnelCredentialVerified credential, TunnelRegistry.Admission admission, CancellationToken ct)
    {
        if (await AskedAsync(socket, ct) is not { } asked)
        {
            await socket.RefuseAsync(WebSocketCloseStatus.InternalServerError, TunnelProtocol.NotResumed);
            return true;
        }

        if (registry.CarriedOnBy(asked.Id) is not { } tunnel || !tunnel.WasAdmittedOn(credential))
        {
            return false;
        }

        switch (await tunnel.ResumeAsync(socket, asked, ct))
        {
            case Resumption.CarriedOn carriedOn:
                // It was registered throughout, so whatever is announced finds it there.
                admission.Dispose();
                logger.LogInformation(
                    "The tunnel of {ServerName} for household {TenantId} was carried on after {Paused} (generation {Generation}): "
                    + "{Sent} messages sent again",
                    tunnel.ServerName, tunnel.TenantId, carriedOn.Paused, tunnel.Generation, carriedOn.Sent);
                await carriedOn.Running;
                Dropped(tunnel);
                return true;
            case Resumption.Overtaken:
                await socket.RefuseAsync(WebSocketCloseStatus.InternalServerError, TunnelProtocol.NotResumed);
                return true;
            default:
                return false;
        }
    }

    // What the server says first on a connection that carries a tunnel on. Null when it says nothing in
    // time, or anything else: no opening is touched for it.
    private async Task<TunnelResume?> AskedAsync(TunnelSocket socket, CancellationToken ct)
    {
        using var asking = new CancellationTokenSource(_askWithin, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, asking.Token);
        try
        {
            return (await socket.ReceiveAsync(either.Token))?.Control() is TunnelResume { Id: not null } asked ? asked : null;
        }
        catch (Exception ex) when (TunnelSocket.IsGone(ex))
        {
            return null;
        }
    }

    // Opens a new tunnel on this socket and carries it until the socket ends. The tunnel itself is not
    // this connection's: one that can be carried on outlives it, and is let go when it closes.
    //
    // It is registered before the server is told that it is admitted. A connection that drops as soon
    // as the server has been told leaves it asking for a tunnel that has to be there by then: one
    // registered late would take the place of whatever it was given instead. And a credential that
    // ended while it was being admitted, which is asked in the same step, is refused before the server
    // is told anything.
    private async Task OpenAsync(
        TunnelSocket socket, TunnelCredentialVerified credential, string presented, bool resumable,
        TunnelRegistry.Admission admission, CancellationToken ct)
    {
        var resume = resumable
            ? new ResumeGrant(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), settings.ResumeWait)
            : null;

        // A server-opened stream is a back-call, which the gateway takes only to its allowlist; with no
        // gateway, each is reset. Nothing the server sends is read before the tunnel is admitted.
        OpenTunnel? admitted = null;
        var mux = new TunnelMux(
            TunnelEnd.Relay,
            resume,
            (_, _) => Task.CompletedTask,
            backCalls is null ? null : (stream, tag) => backCalls.AcceptAsync(Volatile.Read(ref admitted), stream, tag),
            clock);
        var tunnel = new OpenTunnel(
            credential, presented, registry.NextGeneration(), clock.GetUtcNow(), mux, keys, resume);
        Volatile.Write(ref admitted, tunnel);

        // Read before anything can be queued ahead of it, so a key rotated since is sent after it.
        var admits = tunnel.Admitted;
        if (registry.Add(tunnel, credential, admission, out var replaced) is { } ended)
        {
            await tunnel.DisposeAsync();
            await RefuseAsync(socket, credential.ServerName, ended, credential.TenantId);
            return;
        }

        var running = mux.RunAsync(socket, admits, ct);
        logger.LogInformation(
            "The tunnel of {ServerName} for household {TenantId} opened (generation {Generation})",
            tunnel.ServerName, tunnel.TenantId, tunnel.Generation);
        var kept = KeepAsync(tunnel);
        if (replaced is not null)
        {
            await replaced.CloseAsync(WebSocketCloseStatus.PolicyViolation, TunnelProtocol.Replaced);
        }

        await running;
        if (!Dropped(tunnel))
        {
            await kept;
        }
    }

    // Holds a tunnel for as long as it is open, over however many connections, and lets it go.
    private async Task KeepAsync(OpenTunnel tunnel)
    {
        // A deploy's stop says so to every server, which comes back with backoff, rather than holding
        // the agent's shutdown open until its connections are cut. A paused one has no connection to say
        // it on, and closes there and then.
        await using (tunnel)
        await using ((lifetime?.ApplicationStopping ?? CancellationToken.None).Register(() =>
                         _ = tunnel.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, TunnelProtocol.Restarting)))
        {
            await tunnel.Completion;
            var reason = tunnel.Reason ?? "the connection dropped";
            registry.Remove(tunnel, reason);
            logger.LogInformation(
                "The tunnel of {ServerName} for household {TenantId} closed (generation {Generation}): {Reason}",
                tunnel.ServerName, tunnel.TenantId, tunnel.Generation, reason);
        }
    }

    // Whether the tunnel's connection ended and left it paused.
    private bool Dropped(OpenTunnel tunnel)
    {
        if (!tunnel.IsPaused)
        {
            return false;
        }

        logger.LogInformation(
            "The connection of {ServerName}'s tunnel for household {TenantId} dropped (generation {Generation}): "
            + "its calls wait up to {Wait} for it to be carried on",
            tunnel.ServerName, tunnel.TenantId, tunnel.Generation, settings.ResumeWait);
        return true;
    }

    private async Task RefuseAsync(
        TunnelSocket socket, string claimed, TunnelCredentialRefusal reason, string? household)
    {
        Report(claimed, reason, household);
        await socket.RefuseAsync(WebSocketCloseStatus.PolicyViolation, reason.ToString());
    }

    // Null when the accounts service could not say: not the credential's fault, so the server is
    // told to try again rather than that it was refused.
    private async Task<TunnelVerdict?> VerifyAsync(string presented, string claimed, CancellationToken ct)
    {
        if (presented.Length == 0)
        {
            return new TunnelVerdict.Refused(TunnelCredentialRefusal.Unknown);
        }

        try
        {
            return await accounts.VerifyAsync(presented, claimed, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "A tunnel claiming {ServerName} could not be verified: the accounts service did not answer", claimed);
            return null;
        }
    }

    // The credential itself never reaches a log or the feed: only the name it was presented for, and the
    // household the accounts service says it is, so a revoked server knocking every minute is its
    // household's and says whose; an unknown credential is nobody's, the deployment's own.
    private void Report(string claimed, TunnelCredentialRefusal reason, string? household)
    {
        logger.LogWarning("Refused a tunnel claiming {ServerName} for household {TenantId}: its credential is {Reason}",
            claimed, household ?? "unknown", reason);
        metrics.ForHousehold(household).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = RefusedErrorType,
            Message = household is null
                ? $"A tunnel claiming server '{claimed}' was refused: {reason}"
                : $"A tunnel claiming server '{claimed}' of household {household} was refused: {reason}"
        });
    }
}