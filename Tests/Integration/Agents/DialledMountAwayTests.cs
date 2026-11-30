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
    [Fact]
    public async Task ACallToAServerThatIsDown_WasNotSent()
    {
        var server = await StartAsync();
        await using var client = await McpClient.CreateAsync(McpTestSecret.Transport(server.Endpoint));
        await server.DisposeAsync();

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
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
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