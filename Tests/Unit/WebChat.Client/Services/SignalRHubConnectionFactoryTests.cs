using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services;

namespace Tests.Unit.WebChat.Client.Services;

// Against a real hub on a real socket, behind a check that answers as the proxy's does.
public sealed class SignalRHubConnectionFactoryTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly HttpClient _http = new();
    private volatile int _refusedWith;
    private volatile int _over;
    private TaskCompletionSource? _opening;
    private WebApplication _app = null!;
    private SignalRHubConnectionFactory _factory = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            _asked.Enqueue($"{context.Request.Method} {context.Request.Path}");
            if (_opening is not null)
            {
                await _opening.Task;
            }

            if (_refusedWith == 0)
            {
                await next(context);
                Interlocked.Increment(ref _over);
                return;
            }

            context.Response.StatusCode = _refusedWith;
        });
        _app.MapHub<PlainHub>("/hubs/chat");
        await _app.StartAsync();
        _factory = new SignalRHubConnectionFactory(
            new ChannelEndpointResolver(
                new FakeConfigService { Config = new AppConfig(_app.Urls.Single()) }, new FakeNavigationManager()),
            _http);
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
    }

    // Asking the hub how it may be reached, when there is one way, was a round trip in front of every
    // connection: half a second to a second of a poor line, at each opening and each reconnect.
    [Fact]
    public async Task AConnection_IsMadeWithNothingAskedBeforeIt()
    {
        await using var connection = await _factory.CreateAsync();

        await connection.StartAsync();

        (await connection.PingAsync(CancellationToken.None)).ShouldBeTrue();
        _asked.ShouldBe(["GET /hubs/chat"]);
    }

    // A browser says only that a socket did not open. Told no more than that, a signed-out page would try
    // again for as long as it stayed open.
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task ARefusedConnection_SaysWhatRefusedIt(HttpStatusCode status, bool signedOut)
    {
        _refusedWith = (int)status;
        await using var connection = await _factory.CreateAsync();

        var refused = await Should.ThrowAsync<Exception>(() => connection.StartAsync());

        HubRefusal.Is(refused).ShouldBeTrue();
        HubRefusal.IsSignedOut(refused).ShouldBe(signedOut);
    }

    // One of several made beside each other, no longer wanted: it opens all the same, and is closed then rather
    // than left for the hub to give up on.
    [Fact]
    public async Task AConnectionLetGoWhileItOpens_IsClosedOnceItHas()
    {
        _opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = await _factory.CreateAsync();
        using var unwanted = new CancellationTokenSource();
        var starting = connection.StartAsync(unwanted.Token);
        await Tests.Eventually.Until(() => !_asked.IsEmpty, "the socket to be asked for");

        await unwanted.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => starting);
        _opening.SetResult();

        await Tests.Eventually.Until(() => _over == 1, "the hub to see it closed");
    }

    // The hub restarting behind the proxy is one to wait for.
    [Fact]
    public async Task AConnectionThatOnlyFailed_IsNoRefusal()
    {
        _refusedWith = (int)HttpStatusCode.BadGateway;
        await using var connection = await _factory.CreateAsync();

        HubRefusal.Is(await Should.ThrowAsync<Exception>(() => connection.StartAsync())).ShouldBeFalse();
    }

    // Signed out since it was made: the connection it then makes by itself is refused, and it closes instead of
    // asking once a second for as long as the page is open.
    [Fact]
    public async Task AConnectionDroppedAndThenRefused_ClosesInsteadOfTryingOn()
    {
        await using var connection = await _factory.CreateAsync();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await connection.StartAsync();
        _refusedWith = (int)HttpStatusCode.Unauthorized;

        // Lost with the connection it drops, so there may be no answer to it.
        _ = connection.InvokeAsync("Drop");

        await Tests.Eventually.Until(() => closed.Task.IsCompleted, "the connection to give up");
    }

    private sealed class PlainHub : Hub
    {
        public bool Ping() => true;

        // Under it, as a network does: with no word that the connection is over.
        public void Drop() => Context.GetHttpContext()!.Abort();
    }
}