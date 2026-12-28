using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using WebChat.Client.Contracts;

namespace WebChat.Client.Services;

public sealed class SignalRHubConnectionFactory(
    ChannelEndpointResolver endpoints, HttpClient httpClient) : IHubConnectionFactory
{
    public async Task<IChatHubConnection> CreateAsync()
    {
        var address = await endpoints.ResolveAsync("/hubs/chat");

        // Straight to the socket: asking the hub first how it may be reached was a round trip in front of
        // every connection, and the answer is always this.
        var connection = new HubConnectionBuilder()
            .WithUrl(address, options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = (context, cancellationToken) => OpenAsync(context.Uri, address, cancellationToken);
            })
            .WithAutomaticReconnect(new AggressiveRetryPolicy())
            .WithServerTimeout(TimeSpan.FromMinutes(6))
            .WithKeepAliveInterval(TimeSpan.FromSeconds(10))
            .Build();

        return new SignalRHubConnection(connection);
    }

    // A browser says of a socket that did not open only that it did not, and whether the session check
    // refused it is what the page most needs to know (HubRefusal). The same address asked for as a page would
    // is answered by the same check, which says so.
    private async ValueTask<WebSocket> OpenAsync(Uri socketAddress, string address, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        var opening = socket.ConnectAsync(socketAddress, CancellationToken.None);
        try
        {
            await opening.WaitAsync(cancellationToken);
            return socket;
        }
        catch (OperationCanceledException)
        {
            // Not cancelled itself: a browser's socket let go of while it opens opens all the same, and stayed
            // so until the hub had waited fifteen seconds for its first word.
            _ = CloseOnceOpenAsync(socket, opening);
            throw;
        }
        catch (WebSocketException failed)
        {
            socket.Dispose();
            using var answer = await httpClient.GetAsync(address, cancellationToken);
            if (answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new HttpRequestException("The session check refused the connection", failed, answer.StatusCode);
            }

            throw;
        }
    }

    private static async Task CloseOnceOpenAsync(ClientWebSocket socket, Task opening)
    {
        using (socket)
        {
            await opening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}

internal sealed class SignalRHubConnection(HubConnection connection) : IChatHubConnection
{
    public HubConnectionState State => connection.State;

    public event Func<Exception?, Task>? Closed
    {
        add => connection.Closed += value;
        remove => connection.Closed -= value;
    }

    public event Func<Exception?, Task>? Reconnecting
    {
        add => connection.Reconnecting += value;
        remove => connection.Reconnecting -= value;
    }

    public event Func<string?, Task>? Reconnected
    {
        add => connection.Reconnected += value;
        remove => connection.Reconnected -= value;
    }

    public IDisposable On<T>(string methodName, Action<T> handler) => connection.On(methodName, handler);

    public Task StartAsync(CancellationToken cancellationToken = default) => connection.StartAsync(cancellationToken);

    public Task<bool> PingAsync(CancellationToken cancellationToken) =>
        connection.InvokeAsync<bool>("Ping", cancellationToken);

    // These answer rather than decide: whether the connection is live enough to carry a call
    // is settled once, by the live connection that owns this instance. Answering with a hub
    // result here keeps one vocabulary at the seam and lets a fake script not live.
    public async Task<HubResult<T>> InvokeAsync<T>(string methodName, params object?[] args) =>
        HubResult<T>.Answered(await connection.InvokeCoreAsync<T>(methodName, args));

    public async Task<HubResult<Nothing>> InvokeAsync(string methodName, params object?[] args)
    {
        await connection.InvokeCoreAsync(methodName, args);
        return HubResult<Nothing>.Answered(default);
    }

    // Opened rather than handed back lazy: the answer this returns is what the caller branches
    // on, so the transport has to have been reached before it is given one.
    public async Task<HubResult<IAsyncEnumerable<T>>> StreamAsync<T>(string methodName, params object?[] args) =>
        HubResult<IAsyncEnumerable<T>>.Answered(
            await HubStream.OpenAsync(connection.StreamAsyncCore<T>(methodName, args)));

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}

internal sealed class AggressiveRetryPolicy : IRetryPolicy
{
    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        // The hub's session check answering is not a server to wait for: no retry gets a
        // signed-out page or a suspended household back in, and every one asks the accounts
        // service again. Giving up closes the connection, which hands the page to the proxy.
        if (HubRefusal.Is(retryContext.RetryReason))
        {
            return null;
        }

        // First retry is immediate for fast mobile resume; subsequent retries
        // back off slightly to avoid hammering a temporarily unavailable server.
        return retryContext.PreviousRetryCount == 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(1);
    }
}