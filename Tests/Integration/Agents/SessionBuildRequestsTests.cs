using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Security;
using Infrastructure.Agents;
using Infrastructure.Utils;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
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

    // The mounts came with the connection, so nothing is listed or read to find them. Nothing here
    // ships a skill, whose own listing is the one request left.
    [Fact]
    public async Task AServersMounts_ArriveWithTheConnection()
    {
        await using var server = await CountedServer.StartAsync(new FirstMount("one"), new SecondMount("two"));

        await using var session = await BuildAsync(server);

        Mounts(session).ShouldBe(["/one", "/two"]);
        server.Count(RequestMethods.ResourcesRead).ShouldBe(0);
        server.Count(RequestMethods.ResourcesList).ShouldBe(1, "the skills' own listing and no other");
    }

    // A server from before the extension: its resources are all it says.
    [Fact]
    public async Task AServerThatDeclaresNoMounts_IsReadThroughItsResources()
    {
        await using var server = await CountedServer.StartAsync(
            new FirstMount("one"), new SecondMount("two"), declared: extensions => extensions.Remove(Extension));

        await using var session = await BuildAsync(server);

        Mounts(session).ShouldBe(["/one", "/two"], ignoreOrder: true);
        server.Count(RequestMethods.ResourcesRead).ShouldBe(2);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"mounts":{"name":"one"}}""")]
    [InlineData("[]")]
    public async Task ADeclarationWithNoListOfMounts_IsReadThroughItsResources(string declaration)
    {
        await using var server = await CountedServer.StartAsync(
            new FirstMount("one"), declared: extensions => extensions[Extension] = JsonNode.Parse(declaration)!);

        await using var session = await BuildAsync(server);

        Mounts(session).ShouldBe(["/one"]);
        server.Count(RequestMethods.ResourcesRead).ShouldBe(1);
    }

    // As one unreadable resource is: the rest of what the server serves is still mounted, and the
    // list it declared is still the list.
    [Fact]
    public async Task OneUnreadableMountInADeclaration_CostsOnlyItself()
    {
        await using var server = await CountedServer.StartAsync(
            new FirstMount("one"),
            declared: extensions => extensions[Extension] = JsonNode.Parse(
                """{"mounts":[7,null,{"mountPoint":"/nameless"},{"name":"kept","mountPoint":"/kept"}]}""")!);

        await using var session = await BuildAsync(server);

        Mounts(session).ShouldBe(["/kept"]);
        server.Count(RequestMethods.ResourcesRead).ShouldBe(0);
    }

    // Whatever a mount says of itself reads the same by either route, so which one an agent took
    // never shows.
    [Fact]
    public async Task AMount_ReadsTheSameByEitherRoute()
    {
        await using var declaring = await CountedServer.StartAsync(new FirstMount("one"), new SecondMount("two"));
        await using var older = await CountedServer.StartAsync(
            new FirstMount("one"), new SecondMount("two"), declared: extensions => extensions.Remove(Extension));

        await using var fromDeclaration = await BuildAsync(declaring);
        await using var fromResources = await BuildAsync(older);

        Described(fromDeclaration).ShouldBe(Described(fromResources), ignoreOrder: true);
        Described(fromDeclaration).ShouldContain(mount => mount.Contains("\"Workspace\":\"work\""));
    }

    // Every stateless request makes the server's options again, so what is declared in them must not
    // be worked out again, nor be one object that one request could change for the next.
    [Fact]
    public async Task AMountIsDescribedOnce_HoweverManyRequestsArrive()
    {
        var mount = new FirstMount("one");
        await using var server = await CountedServer.StartAsync(mount);

        await using var first = await BuildAsync(server);
        await using var second = await BuildAsync(server);
        await second.ClientManager.Clients.Single().ReadResourceAsync("filesystem://one");

        mount.Described.ShouldBe(1);
        server.Declarations.Count.ShouldBeGreaterThan(1);
        server.Declarations.Distinct(ReferenceEqualityComparer.Instance).Count().ShouldBe(server.Declarations.Count);
    }

    [Fact]
    public async Task AServerWithNoFilesystem_DeclaresNone()
    {
        await using var server = await CountedServer.StartAsync();

        server.Client.ServerCapabilities.Extensions?.ContainsKey(Extension).ShouldBeFalse();
        server.Client.ServerCapabilities.Tools.ShouldNotBeNull();
    }

    [Fact]
    public async Task ADeclaration_LeavesTheServersOtherCapabilitiesAlone()
    {
        await using var server = await CountedServer.StartAsync(
            new FirstMount("one"), declared: extensions => extensions["example.com/other"] = new JsonObject());

        var capabilities = server.Client.ServerCapabilities;

        capabilities.Tools.ShouldNotBeNull();
        capabilities.Resources.ShouldNotBeNull();
        capabilities.Extensions.ShouldNotBeNull().Keys.ShouldBe([Extension, "example.com/other"], ignoreOrder: true);
    }

    // An agent speaking a revision from before extensions is answered as it always was.
    [Fact]
    public async Task AConnectionOnAnOlderRevision_StillMountsWhatTheServerServes()
    {
        await using var server = await CountedServer.StartAsync(new FirstMount("one"));
        await using var client = await McpClient.CreateAsync(
            McpTestSecret.Transport(server.Endpoint), new McpClientOptions { ProtocolVersion = "2025-06-18" });
        var registry = new VirtualFileSystemRegistry();

        (await Discovery.MountAsync(registry, client)).ShouldBeEmpty();

        client.NegotiatedProtocolVersion.ShouldBe("2025-06-18");
        registry.GetMounts().Select(m => m.MountPoint).ShouldBe(["/one"]);
    }

    private const string Extension = FileSystemServerResource.Extension;

    private static IReadOnlyList<string> Described(ThreadSession session) =>
        [.. session.FileSystemRegistry.ShouldNotBeNull().GetMounts().Select(m => JsonSerializer.Serialize(m))];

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

        public McpClient Client => _server.Client;

        // What each request's own options declared, in the order they were made.
        public ConcurrentQueue<object> Declarations { get; } = new();

        public int Count(string method) => _received.Count(m => m == method);

        // `declared` changes what the server declares after its registrations have, which is how a
        // server from before the extension, or one that declares it badly, is stood in for.
        public static async Task<CountedServer> StartAsync(
            FirstMount? first = null, SecondMount? second = null, Action<IDictionary<string, object>>? declared = null)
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

                services.PostConfigure<McpServerOptions>(options =>
                {
                    if (options.Capabilities?.Extensions is { } extensions)
                    {
                        counted.Declarations.Enqueue(extensions);
                        declared?.Invoke(extensions);
                    }
                });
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

    private sealed class FirstMount(string name) : Mount(name)
    {
        private int _described;

        // How often it was described: the workspace is read by nothing else.
        public int Described => Volatile.Read(ref _described);

        public override string Workspace
        {
            get
            {
                Interlocked.Increment(ref _described);
                return "work";
            }
        }
    }

    private sealed class SecondMount(string name) : Mount(name);
}