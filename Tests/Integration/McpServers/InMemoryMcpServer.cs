using System.ComponentModel;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServers;

// A real MCP server over real HTTP, booted from whichever hosting call is under test. The filter
// rules are about what a caller sees, and the only way to see it is to call a tool.
public static class InMemoryMcpServer
{
    // A caller may name the port when it needs the address before the server exists — a connection
    // that must retry until its channel server comes up, say. A server that also answers on routes
    // of its own maps them through `map`, after /mcp as its Program.cs does, and one that serves
    // files is given the directory they are served from.
    public static async Task<RunningServer> StartAsync(
        Action<IServiceCollection> configure, int? port = null, Action<WebApplication>? map = null,
        string? webRoot = null)
    {
        var owned = port is null;
        WebApplication build(int on)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = webRoot });
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, on));
            configure(builder.Services);

            var built = builder.Build();
            built.MapMcp("/mcp");
            map?.Invoke(built);
            return built;
        }

        // A port the server takes for itself moves when it was taken before the bind; one a test
        // named is the address that test already handed out, so it stays, and a bind lost on it is
        // the test's to start again (TestPort.StartAsync).
        WebApplication app;
        if (port is null)
        {
            (var taken, app) = await TestPort.StartWebAsync(build);
            port = taken;
        }
        else
        {
            app = await TestPort.StartedAsync(build(port.Value));
        }

        return new RunningServer(app, $"http://localhost:{port}/mcp") { OwnedPort = owned ? port : null };
    }

    public static string Text(CallToolResult result) =>
        string.Join("|", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
}

// Endpoint is handed back so a test can point a real client — the agent's own McpChannelConnection,
// say — at this server instead of using the one built above.
public sealed record RunningServer(WebApplication App, string Endpoint) : IAsyncDisposable
{
    // The server's own client, connected when a test first asks for it: most of the eleven hundred
    // servers a run starts are reached by their routes or by a client of the test's own, and a handshake
    // for each at start was twenty seconds of the run nobody read. Its secret is presented whether or
    // not the server is gated: a server booted from a hosting call asks for it, and one booted from the
    // bare SDK ignores the header. Off the caller's context, since the first reader waits on it.
    private readonly Lazy<McpClient> _client = new(() =>
        Task.Run(() => McpClient.CreateAsync(McpTestSecret.Transport(Endpoint))).GetAwaiter().GetResult());

    public McpClient Client => _client.Value;

    // Only a port the server took for itself goes back to the pool: one a test handed in is that
    // test's, which may be about to start the next server on it.
    internal int? OwnedPort { get; init; }

    public async ValueTask DisposeAsync()
    {
        if (_client.IsValueCreated)
        {
            await _client.Value.DisposeAsync();
        }

        await App.StopAsync();
        await App.DisposeAsync();
        if (OwnedPort is { } port)
        {
            TestPort.Release(port);
        }
    }
}

[McpServerToolType]
public sealed class FailingTools
{
    [McpServerTool(Name = "throws")]
    [Description("Test tool that always throws.")]
    public static string Throws() => throw new InvalidOperationException("boom");

    // An HttpClient timeout throws TaskCanceledException (an OperationCanceledException subclass)
    // with no caller cancellation behind it. The tool's own token is never touched.
    [McpServerTool(Name = "times_out")]
    [Description("Test tool that fails like an HttpClient timeout: cancelled, but not by the caller.")]
    public static string TimesOut() => throw new TaskCanceledException();

    // Hangs until the request's own token is cancelled, so a test can drive a genuine
    // caller-cancelled OperationCanceledException instead of a tool-thrown one.
    [McpServerTool(Name = "hangs")]
    [Description("Test tool that hangs until the caller's own token is cancelled.")]
    public static Task Hangs(CancellationToken cancellationToken) =>
        Task.Delay(Timeout.Infinite, cancellationToken);
}
// What a registration added, without booting anything. Counting filters is the one question both
// hosting calls and every real server are asked, so it is written once.
public static class McpServerProbe
{
    public static Task<int> CallToolFilterCountAsync(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return CallToolFilterCountAsync(services);
    }

    public static async Task<int> CallToolFilterCountAsync(IServiceCollection services)
    {
        await using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<McpServerOptions>>()
            .Value.Filters.Request.CallToolFilters.Count;
    }
}