using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcp.Hosting.Tunnel;

// A listener of this server's that the relay may open streams to, by tag. Every tunnelled server has
// its /mcp listener under "mcp" without saying so; a server with a second listener the proxy routes
// pages to names it here.
public sealed record TunnelListener(string Tag, int Port);

// The server's end of its tunnel: one outbound WebSocket to the relay, kept open for as long as the
// server runs and opened again with backoff whenever it drops. A tunnel that can be carried on outlives
// the connection that dropped: its streams stay open, and the next connection asks the relay to go on
// with them. Every stream the relay opens becomes
// a TCP connection to one of this server's own listeners on loopback, carrying the relay's bytes as
// they are — so the credential gate, the call-token gate and the pages listener see the request
// exactly as if it had been dialled, and none of them knows a tunnel exists.
//
// The relay's control messages say who the tunnel is for and what the agent's keys are; they land
// in TunnelTrust, which the call-token gate checks against.
internal sealed class TunnelClient(
    TunnelSettings settings,
    TunnelTrust trust,
    TunnelLink link,
    IServiceProvider services,
    ILogger<TunnelClient> logger) : BackgroundService
{
    // A test that walks the backoff hands the client its clock under this key.
    internal const string ClockKey = "tunnel";

    // How long an attempt to carry a dropped tunnel on is given, from dialling to the relay's answer. It
    // leaves room for several within the wait, and for the relay to ask the accounts service.
    private static readonly TimeSpan _answerWithin = TimeSpan.FromSeconds(15);

    // How long the relay is given to hear that this server is stopping.
    private static readonly TimeSpan _stopWithin = TimeSpan.FromSeconds(2);

    // The tunnel the relay admitted, over however many connections, until it closes or a new one takes
    // its place; how to carry it on, where it can be; and how often that has been tried.
    private sealed class Opening(TunnelMux mux, ResumeGrant? grant)
    {
        public TunnelMux Mux => mux;

        public ResumeGrant? Grant => grant;

        public long Attempts { get; set; }
    }

    private Opening? _opening;

    private readonly TimeProvider _clock = services.GetKeyedService<TimeProvider>(ClockKey) ?? TimeProvider.System;

    // Read once: a file that is not a certificate fails the server's start naming the setting, rather
    // than every open failing one at a time.
    private readonly X509Certificate2? _hubAuthority = settings.HubCertificateAuthority.Length > 0
        ? X509Certificate2.CreateFromPem(File.ReadAllText(settings.HubCertificateAuthority))
        : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Its listeners' ports are only known once the server is listening, and a stream opened before
        // that would have nowhere to go.
        await StartedAsync(stoppingToken);
        var listeners = Listeners();
        var next = settings.ReconnectAfter;

        // From the moment the host begins to stop, not from this service's turn: the listeners stop
        // first, and wait for the very calls that the tunnel's end is what ends.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        var stopping = stop.Token;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var outcome = await OpenAsync(listeners, stopping);
                // One that dropped starts again from the first wait, however long the last one was, and
                // is tried often for as long as it may be carried on. The backoff is held there too, and
                // grows from there once that is over: left to grow unseen, it would go from every few
                // seconds to its longest at once, just when the network may be back.
                var atMost = _opening is { Mux.IsPaused: true }
                    ? Shorter(settings.ResumeRetryAtMost, settings.ReconnectAtMost)
                    : settings.ReconnectAtMost;
                var wait = outcome switch
                {
                    Outcome.Admitted => settings.ReconnectAfter,
                    Outcome.Refused => settings.ReconnectAtMost,
                    _ => Shorter(next, atMost)
                };
                next = Shorter((outcome == Outcome.Admitted ? settings.ReconnectAfter : next) * 2, atMost);

                await Task.Delay(wait, _clock, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        finally
        {
            await LetGoAsync();
        }
    }

    // The system's roots vouched for it, or the authority this server was told of did. Only the chain
    // is ever taken on the authority's word: a certificate for another name, or none, is refused. The
    // authority is a root, and the hub's certificate is issued under an intermediate it serves beside
    // it (Caddy's local CA does): what the hub sent is offered to the chain, never trusted by itself.
    private static bool IssuedForTheHub(
        X509Certificate? presented, X509Chain? sent, SslPolicyErrors errors, X509Certificate2 authority)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (errors != SslPolicyErrors.RemoteCertificateChainErrors || presented is null)
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(authority);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ExtraStore.AddRange(
            sent?.ChainElements.Skip(1).Select(e => e.Certificate).ToArray() ?? []);
        using var certificate = new X509Certificate2(presented);
        return chain.Build(certificate);
    }

    private static TimeSpan Shorter(TimeSpan one, TimeSpan other) => one < other ? one : other;

    // One connection to the hub, from dialling it until it ends: it carries on the tunnel that dropped,
    // where there is one the relay can, and opens a new one otherwise.
    private async Task<Outcome> OpenAsync(IReadOnlyDictionary<string, int> listeners, CancellationToken ct)
    {
        var dropped = _opening is { Mux.IsPaused: true } paused ? paused : null;
        using var webSocket = Dialling(dropped is not null);

        // A dial on a network that has gone can take minutes to fail, which is longer than a dropped
        // tunnel waits: one made to carry it on is given up in time to try again.
        using var late = new CancellationTokenSource(dropped is null ? Timeout.InfiniteTimeSpan : _answerWithin, _clock);
        using var dialling = CancellationTokenSource.CreateLinkedTokenSource(ct, late.Token);
        try
        {
            await webSocket.ConnectAsync(new Uri(settings.Hub), dialling.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("The tunnel to {Hub} could not be opened: {Reason}", settings.Hub, ex.Message);
            return Outcome.Failed;
        }
        catch (OperationCanceledException)
        {
            return Outcome.Failed;
        }

        var socket = new TunnelSocket(webSocket);
        var carried = await AnswerAsync(socket, dropped, dialling.Token) switch
        {
            TunnelResumed resumed when dropped is not null => await CarryOnAsync(socket, dropped, resumed, ct),
            TunnelAdmitted admitted => await CarryAsync(socket, admitted, listeners, ct),
            _ => false
        };

        if (ct.IsCancellationRequested)
        {
            return Outcome.Failed;
        }

        // Said on purpose, to an attempt to carry it on as much as to an open one.
        if (TunnelProtocol.Ends(socket.Reason))
        {
            await LetGoAsync();
        }

        var reason = socket.Reason ?? "the connection dropped";
        if (socket.CloseStatus == WebSocketCloseStatus.PolicyViolation)
        {
            logger.LogError(
                "The relay {Verdict} this server's tunnel as {ServerName}: {Reason}",
                carried ? "closed" : "refused", settings.ServerName, reason);
            return Outcome.Refused;
        }

        if (!carried)
        {
            logger.LogWarning("The tunnel to {Hub} closed before the relay admitted it: {Reason}", settings.Hub, reason);
            return Outcome.Failed;
        }

        if (_opening is { Mux.IsPaused: true } waiting)
        {
            logger.LogWarning(
                "The connection to {Hub} dropped: its calls wait up to {Wait} for the tunnel to be carried on",
                settings.Hub, waiting.Grant?.Wait);
        }
        else
        {
            logger.LogWarning("The tunnel to {Hub} closed: {Reason}", settings.Hub, reason);
        }

        return Outcome.Admitted;
    }

    private ClientWebSocket Dialling(bool resumes)
    {
        var webSocket = new ClientWebSocket();
        webSocket.Options.SetRequestHeader("Authorization", SharedSecret.Header(settings.Credential));
        webSocket.Options.SetRequestHeader(TunnelProtocol.ServerHeader, settings.ServerName);
        if (settings.Protocol >= TunnelProtocol.Resumable)
        {
            webSocket.Options.SetRequestHeader(
                TunnelProtocol.ProtocolHeader, TunnelProtocol.Resumable.ToString(CultureInfo.InvariantCulture));
        }

        if (resumes)
        {
            webSocket.Options.SetRequestHeader(TunnelProtocol.ResumeHeader, "1");
        }

        webSocket.Options.KeepAliveInterval = settings.KeepAlive;
        webSocket.Options.KeepAliveTimeout = settings.KeepAliveTimeout;
        if (_hubAuthority is not null)
        {
            webSocket.Options.RemoteCertificateValidationCallback = (_, certificate, sent, errors) =>
                IssuedForTheHub(certificate, sent, errors, _hubAuthority);
        }

        return webSocket;
    }

    // What the relay says first, once it has been asked to carry the dropped tunnel on where there is
    // one: that it has, or that it admits a new one. Null when it closed the socket, or it went away or
    // took too long, before saying either. Nothing else comes before it, and a relay newer than this
    // server may say things it does not know.
    private static async Task<TunnelControl?> AnswerAsync(TunnelSocket socket, Opening? dropped, CancellationToken ct)
    {
        try
        {
            if (dropped is { Grant: { } grant })
            {
                // Nothing more of the relay's can be handled while it is paused, so the count holds.
                await socket.SendAsync(new TunnelResume(grant.Id, dropped.Mux.Received, ++dropped.Attempts), ct);
            }

            while (await socket.ReceiveAsync(ct) is { } message)
            {
                if (message.Control() is (TunnelAdmitted or TunnelResumed) and var answer)
                {
                    return answer;
                }
            }
        }
        catch (Exception ex) when (TunnelSocket.IsGone(ex))
        {
            socket.Abort();
        }

        return null;
    }

    // As CarryAsync does, for the tunnel that dropped. False when the tunnel closed here while the relay was being asked: it
    // is given up, and the next connection, which has nothing to carry on, replaces it there too.
    private async Task<bool> CarryOnAsync(TunnelSocket socket, Opening dropped, TunnelResumed resumed, CancellationToken ct)
    {
        if (await dropped.Mux.ResumeAsync(
                socket, resumed.Received, dropped.Attempts, answers: false, CancellationToken.None)
            is not Resumption.CarriedOn carriedOn)
        {
            socket.Abort();
            await LetGoAsync();
            return false;
        }

        logger.LogInformation(
            "The tunnel to {Hub} was carried on after {Paused}: {Sent} messages sent again",
            settings.Hub, carriedOn.Paused, carriedOn.Sent);
        await UntilItEndsAsync(dropped.Mux, carriedOn.Running, ct);
        return true;
    }

    // Until the connection ends. The server's stop is said on it rather than cutting it: cut, it is one
    // that dropped, and the relay would wait for a server that is not coming back. The streams are left
    // to end with the tunnel, after that has been said, or a call would end as a broken connection
    // before the relay knew that its server had gone.
    private static async Task UntilItEndsAsync(TunnelMux mux, Task running, CancellationToken stopping)
    {
        await using (stopping.Register(() => _ = StopAsync(mux)))
        {
            await running;
        }
    }

    private static async Task StopAsync(TunnelMux mux)
    {
        var told = Task.WhenAll(
            mux.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, TunnelProtocol.Stopping), mux.Completion);
        await Task.WhenAny(told, Task.Delay(_stopWithin));
        await mux.DisposeAsync();
    }

    // Until this connection ends. The relay takes protocol 2 by saying how to carry the tunnel on, and
    // only where this server offered it.
    private async Task<bool> CarryAsync(
        TunnelSocket socket, TunnelAdmitted admitted, IReadOnlyDictionary<string, int> listeners, CancellationToken ct)
    {
        // A new tunnel is the relay's word that the one that dropped is gone there. Every stream of it
        // ends before anything of the new one is read: the two number theirs alike.
        await LetGoAsync();

        trust.Admit(admitted.TenantId, admitted.Audience, admitted.Keys);
        logger.LogInformation(
            "The relay admitted this server's tunnel as {ServerName} of household {TenantId}",
            admitted.ServerName, admitted.TenantId);

        var grant = settings.Protocol >= TunnelProtocol.Resumable ? admitted.Resume : null;
        var mux = new TunnelMux(
            TunnelEnd.Server,
            grant,
            (control, _) =>
            {
                if (control is TunnelKeys keys)
                {
                    trust.Rotate(keys.Keys);
                }

                return Task.CompletedTask;
            },
            (stream, tag) => PipeAsync(stream, tag, listeners),
            _clock);
        _opening = new Opening(mux, grant);
        // Back-calls go out only once the relay has said who this tunnel is for, and go on going out,
        // to wait, while it is paused.
        link.Admitted(mux);
        await UntilItEndsAsync(mux, mux.RunAsync(socket, null, CancellationToken.None), ct);
        return true;
    }

    private async Task LetGoAsync()
    {
        if (_opening is { } opening)
        {
            _opening = null;
            link.Ended(opening.Mux);
            await opening.Mux.DisposeAsync();
        }
    }

    // One stream is one TCP connection to the listener its tag names, for as long as either end
    // keeps it open. The tunnel's close ends every stream, and with it this.
    private static async Task PipeAsync(
        TunnelStream stream, string tag, IReadOnlyDictionary<string, int> listeners)
    {
        if (!listeners.TryGetValue(tag, out var port))
        {
            stream.Reset($"this server has no '{tag}' listener");
            return;
        }

        // What the relay sends is written as it arrives, and a request comes in at least two writes: with
        // Nagle's algorithm on, the second waits ~41 ms for the listener's delayed acknowledgement
        // (TunnelRelayTests), on every tool call and every piece of a reply.
        using var connection = new TcpClient { NoDelay = true };
        try
        {
            await connection.ConnectAsync(IPAddress.Loopback, port);
        }
        catch (SocketException)
        {
            stream.Reset($"the '{tag}' listener did not answer");
            return;
        }

        await using (stream)
        await using (var network = connection.GetStream())
        {
            try
            {
                await Task.WhenAny(stream.CopyToAsync(network), network.CopyToAsync(stream));
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
            }
        }
    }

    private async Task StartedAsync(CancellationToken ct)
    {
        var started = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted;
        if (started.IsCancellationRequested)
        {
            return;
        }

        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var onStarted = started.Register(() => signal.TrySetResult());
        await using var onStopping = ct.Register(() => signal.TrySetCanceled(ct));
        await signal.Task;
    }

    // The /mcp listener is the first the server bound unless it named one, or serves none; any other
    // is named.
    private IReadOnlyDictionary<string, int> Listeners()
    {
        var named = services.GetServices<TunnelListener>().ToDictionary(l => l.Tag, l => l.Port);
        var bound = services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        if (!named.ContainsKey(TunnelProtocol.McpTag) && services.GetService<ServesNoMcp>() is null
            && bound.FirstOrDefault() is { } first)
        {
            named[TunnelProtocol.McpTag] = BindingAddress.Parse(first).Port;
        }

        return named;
    }

    private enum Outcome
    {
        Admitted,
        Refused,
        Failed
    }
}