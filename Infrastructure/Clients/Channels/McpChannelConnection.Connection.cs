using Domain.DTOs.Channel;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Clients.Channels;

// Dialling, the health probe, and letting a replaced client go once its replies are answered.
public sealed partial class McpChannelConnection
{
    // The SDK's default handshake timeout is a minute, past the health-check cadence. The handshake is one
    // round trip to a server that already accepted the connection; anything slower is the retry's business.
    private static readonly TimeSpan _initializationTimeout = TimeSpan.FromSeconds(10);

    public Task ConnectAsync(string endpoint, CancellationToken ct) =>
        ConnectAsync(McpServerEndpoint.Configured(endpoint, mcpSecret), ct);

    // A dialled server presents the endpoint's credential; a household's server is reached through its
    // tunnel's client, which presents the tunnel's own, signed for the synthetic address it was admitted with.
    public async Task ConnectAsync(McpServerEndpoint endpoint, CancellationToken ct)
    {
        // Two pumps share one subscriberId and displace each other's waiter.
        await StopPumpAsync();

        var client = await McpClient.CreateAsync(
            McpClientManager.TransportFor(endpoint, callTokens),
            new McpClientOptions
            {
                ClientInfo = new Implementation
                {
                    Name = $"{ChannelProtocol.ChannelClientNamePrefix}{ChannelId}",
                    Version = "1.0.0"
                },
                InitializationTimeout = _initializationTimeout
            },
            cancellationToken: ct);

        var former = _replies;
        _opening = endpoint.Opening;
        _replies = new ChannelReplies(client);
        _client = client;
        former?.Replaced();
        _pumpCts = new CancellationTokenSource();
        // Handed its own generation's client rather than reading the field, which a reconnect nulls.
        _pumpTask = PumpAsync(client, _pumpCts.Token);
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        var client = _client;
        if (client is null)
        {
            return false;
        }

        // A check its tunnel dropped under says nothing of the server: it decides nothing and is made again
        // once the tunnel is back. Resumes is read first, or a tunnel carried on in between would be missed.
        var opening = _opening;
        long carriedOn = 0;
        if (opening is not null)
        {
            carriedOn = opening.Resumes;
            if (!await opening.ConnectedAsync(ct))
            {
                return false;
            }
        }

        try
        {
            // The listing is the probe's answer too: the server behind a client can be replaced without a
            // reconnect (a recreated container), and a tool it gained must not stay unseen until a restart.
            // Bounded, since a dialled server's calls have no HttpClient timeout (channels.md): a probe never
            // answered would hold the run for good.
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probe.CancelAfter(healthCheckTimeout ?? healthCheckInterval ?? HealthCheckInterval);
            var tools = await client.ListToolsAsync(cancellationToken: probe.Token);
            if (ReferenceEquals(_client, client))
            {
                _tools = new ToolSet(client, tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal));
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller's shutdown, not ill health: false would reconnect on a cancelled token, connect
            // nothing, and leave what follows working a dead client believed up. Any other cancellation is
            // not connected (ADR 0011).
            throw;
        }
        catch when (opening is not null && (!opening.IsConnected || opening.Resumes != carriedOn))
        {
            return await IsHealthyAsync(ct);
        }
        catch
        {
            return false;
        }
    }

    public Task ReconnectAsync(string endpoint, CancellationToken ct) =>
        ReconnectAsync(McpServerEndpoint.Configured(endpoint, mcpSecret), ct);

    // Not connected until it is again (ADR 0011), but for replies (_replies).
    public async Task ReconnectAsync(McpServerEndpoint endpoint, CancellationToken ct)
    {
        await StopPumpAsync();
        if (_client is not null && _replies is { } former)
        {
            _client = null;
            _lettingGo = Task.WhenAll(_lettingGo, LetGoAsync(former, _opening, _ending.Token));
        }

        await ConnectAsync(endpoint, ct);
    }

    // Once another client has taken its place and no reply is on its way, or else after replyWithin: waiting
    // on a reply to a server really gone holds up every other channel. What else it held (an approval, an
    // offer) ends with it. Time the tunnel is paused does not count: a reply waits out a pause.
    private async Task LetGoAsync(ChannelReplies former, ITunnelOpening? opening, CancellationToken ending)
    {
        var within = replyWithin ?? HealthCheckInterval;
        try
        {
            while (true)
            {
                var carriedOn = opening?.Resumes;
                if (opening is not null && !await opening.ConnectedAsync(ending))
                {
                    break;
                }

                try
                {
                    await former.Done.WaitAsync(within, ending);
                    break;
                }
                catch (TimeoutException) when (opening is not null && (!opening.IsConnected || opening.Resumes != carriedOn))
                {
                }
            }
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }

        Interlocked.CompareExchange(ref _replies, null, former);
        await CloseAsync(former);
    }

    private async Task CloseAsync(ChannelReplies replies)
    {
        replies.Close();
        try
        {
            await replies.Client.DisposeAsync();
        }
        catch (Exception ex)
        {
            // Nothing is left for it to say, and a run that ends never faults for it.
            logger?.LogDebug(ex, "Letting go of a connection to channel {ChannelId} failed", ChannelId);
        }
    }

    private async Task DisconnectAsync()
    {
        await StopPumpAsync();
        var current = _client is null ? null : _replies;
        _client = null;
        _replies = null;
        await _ending.CancelAsync();
        await _lettingGo;
        _ending.Dispose();
        _ending = new CancellationTokenSource();
        if (current is not null)
        {
            await CloseAsync(current);
        }
    }
}