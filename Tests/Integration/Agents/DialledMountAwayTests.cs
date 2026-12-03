using System.Net;
using System.Net.Sockets;
using System.Text;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Security;
using Domain.Tools;
using Infrastructure.Agents.Mcp;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Integration.Agents;

// A mount on a server dialled at a URL, with no tunnel to say that the server went: what a failed
// call can still say. A connection that was never made carried nothing. One that broke under the call
// may have, so its outcome is unknown.
public class DialledMountAwayTests
{
    // Down as its client sees it: every connection is a new one, and refused. A server that is stopped for
    // it proves less. Its port is anybody's once it is let go, and a connection kept from before may not be
    // known to have closed: over either, the call does go out, and its outcome is rightly unknown.
    [Fact]
    public async Task ACallToAServerThatIsDown_WasNotSent()
    {
        await using var server = await StartAsync();
        // Bound and never listening: it refuses everybody, and nobody else can have it.
        using var refusing = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        refusing.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint reached = new IPEndPoint(IPAddress.Loopback, new Uri(server.Endpoint).Port);
        using var http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = async (_, ct) => await ConnectAsync(reached, ct)
        });
        await using var client = await McpClient.CreateAsync(McpTestSecret.UnsignedTransport(server.Endpoint, http));
        reached = refusing.LocalEndPoint!;

        var error = await ExecAsync(new McpFileSystemBackend(client, "probe", advertisedOperations: null));

        error.ErrorCode.ShouldBe(ToolError.Codes.TransientDependency, error.Message);
        error.Message.ShouldContain("not sent");
        error.Message.ShouldNotContain("unknown");
        error.Hint.ShouldNotBeNull().ShouldContain("You cannot retry it yourself");
    }

    // The request arrives whole and the connection then breaks, as it does when a container is killed
    // under the call.
    [Fact]
    public async Task ACallWhoseConnectionBreaks_HasAnUnknownOutcome()
    {
        await using var server = await StartAsync();
        await using var breaking = new BreakingConnections(new Uri(server.Endpoint).Port);
        await using var client = await McpClient.CreateAsync(McpTestSecret.Transport(breaking.Endpoint));
        breaking.BreakOnceACallArrives = true;

        var error = await ExecAsync(new McpFileSystemBackend(client, "probe", advertisedOperations: null));

        error.ErrorCode.ShouldBe(ToolError.Codes.TransientDependency, error.Message);
        error.Message.ShouldContain("unknown");
        error.Message.ShouldNotContain("not sent");
        error.Hint.ShouldNotBeNull().ShouldContain("check what it did");
        error.Hint.ShouldContain("You cannot retry it yourself");
    }

    private static async Task<Stream> ConnectAsync(EndPoint to, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(to, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static Task<RunningServer> StartAsync() =>
        InMemoryMcpServer.StartAsync(services => services.AddToolServer(new ProbeSettings()).WithTools<FailingTools>());

    private static async Task<ToolErrorResult> ExecAsync(McpFileSystemBackend mount) =>
        (await mount.ExecAsync("/", "true", null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)))
        .ShouldBeOfType<FsResult<FsExecResult>.Err>().Error;

    private sealed record ProbeSettings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // Passes connections on to the server until told to break the one a tool call arrives on.
    private sealed class BreakingConnections : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopping = new();
        private readonly int _port;
        private readonly Task _accepting;

        public BreakingConnections(int port)
        {
            _port = port;
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public bool BreakOnceACallArrives { get; set; }

        public string Endpoint => $"http://localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}/mcp";

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    _ = PassAsync(await _listener.AcceptTcpClientAsync(_stopping.Token));
                }
            }
            // Or the listener stopped between two accepts, which says "Not listening" (CuttableLinkTests).
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException
                                       || (ex is InvalidOperationException && _stopping.IsCancellationRequested))
            {
            }
        }

        private async Task PassAsync(TcpClient from)
        {
            using (from)
            using (var to = new TcpClient())
            {
                try
                {
                    await to.ConnectAsync(IPAddress.Loopback, _port, _stopping.Token);
                    var back = to.GetStream().CopyToAsync(from.GetStream(), _stopping.Token);
                    var buffer = new byte[64 * 1024];
                    while (await from.GetStream().ReadAsync(buffer, _stopping.Token) is > 0 and var read)
                    {
                        if (BreakOnceACallArrives && Encoding.UTF8.GetString(buffer, 0, read).Contains("tools/call"))
                        {
                            from.LingerState = new LingerOption(true, 0);
                            return;
                        }

                        await to.GetStream().WriteAsync(buffer.AsMemory(0, read), _stopping.Token);
                    }

                    await back;
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            _listener.Stop();
            await _accepting;
            _stopping.Dispose();
        }
    }
}