using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Security;
using Infrastructure.Agents;
using Infrastructure.Utils;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Integration.Agents;

// What building a session asks of each server, counted where the requests arrive. A server across a
// real network answers each of them a round trip later, on the path somebody's first reply waits on.
public class SessionBuildRequestsTests
{
    [Fact]
    public async Task EachServer_IsAskedForItsToolsOnce()
    {
        await using var one = await CountedServer.StartAsync(new FirstMount("one"));
        await using var two = await CountedServer.StartAsync(new FirstMount("two"));

        await using var session = await BuildAsync(one, two);

        Mounts(session).ShouldBe(["/one", "/two"]);
        one.Count(RequestMethods.ToolsList).ShouldBe(1);
        two.Count(RequestMethods.ToolsList).ShouldBe(1);
    }

    [Fact]
    public async Task AServerOfSeveralFilesystems_IsAskedForItsToolsOnce()
    {
        await using var server = await CountedServer.StartAsync(new FirstMount("one"), new SecondMount("two"));

        await using var session = await BuildAsync(server);

        Mounts(session).ShouldBe(["/one", "/two"]);
        server.Count(RequestMethods.ToolsList).ShouldBe(1);
    }

    [Fact]
    public async Task AServerWithNoFilesystem_IsAskedForItsToolsOnce()
    {
        await using var server = await CountedServer.StartAsync();

        await using var session = await BuildAsync(server);

        session.FileSystemRegistry.ShouldBeNull();
        session.ClientManager.Tools.Select(t => t.Name).ShouldContain(name => name.EndsWith("__throws"));
        server.Count(RequestMethods.ToolsList).ShouldBe(1);
    }

    private static IReadOnlyList<string> Mounts(ThreadSession session) =>
        [.. session.FileSystemRegistry.ShouldNotBeNull().GetMounts().Select(m => m.MountPoint)];

    private static Task<ThreadSession> BuildAsync(params CountedServer[] servers) =>
        ThreadSession.CreateAsync(
            [.. servers.Select(s => McpServerEndpoint.Configured(s.Endpoint, McpTestSecret.Value))],
            "session-requests-test",
            "test-user",
            "the agent under test",
            [],
            new HashSet<string> { "glob" },
            null,
            CancellationToken.None);

    private sealed class CountedServer : IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _received = new();
        private RunningServer _server = null!;

        public string Endpoint => _server.Endpoint;

        public int Count(string method) => _received.Count(m => m == method);

        public static async Task<CountedServer> StartAsync(FirstMount? first = null, SecondMount? second = null)
        {
            var counted = new CountedServer();
            counted._server = await InMemoryMcpServer.StartAsync(services =>
            {
                var mcp = services.AddToolServer(new ProbeSettings())
                    .WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
                    {
                        if (context.JsonRpcMessage is JsonRpcRequest { Method: var method })
                        {
                            counted._received.Enqueue(method);
                        }

                        await next(context, ct);
                    }));
                if (first is null && second is null)
                {
                    mcp.WithTools<FailingTools>();
                }

                if (first is not null)
                {
                    services.AddSingleton(first);
                    mcp.AddFileSystemTools<FirstMount>().AddFileSystemResource<FirstMount>();
                }

                if (second is not null)
                {
                    services.AddSingleton(second);
                    mcp.AddFileSystemTools<SecondMount>().AddFileSystemResource<SecondMount>();
                }
            });
            // Whatever the harness's own client asked while it connected is not the session's.
            counted._received.Clear();
            return counted;
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }

    private sealed record ProbeSettings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    private abstract class Mount(string name) : FileSystemBackendBase
    {
        public override string FilesystemName => name;

        public override string DescribeMount => $"The {name}.";

        public override Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
            Task.FromResult(Glob([]));
    }

    private sealed class FirstMount(string name) : Mount(name);

    private sealed class SecondMount(string name) : Mount(name);
}