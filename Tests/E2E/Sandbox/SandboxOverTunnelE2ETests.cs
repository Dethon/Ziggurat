using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Tools.FileSystem;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Infrastructure.Tunnels;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using Tests.Integration.Tunnels;
using Tests.Unit;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.E2E.Sandbox;

// The sandbox as a household's server: its own image, told a hub, a credential, its name and the
// loopback port its bridge back-call goes out from, and nothing else — no deployment secret, no
// address of the agent's. The agent reaches its exec through the tunnel, and the command's FUSE
// daemon reaches the agent's bridge back through the same tunnel, so a command reads and writes the
// session's other mounts exactly as it does on the deployment's network.
[Trait("Category", "E2E")]
public class SandboxOverTunnelE2ETests(TunnelledSandbox stack) : IClassFixture<TunnelledSandbox>
{
    [SkippableFact]
    public async Task ACommand_ReadsAndWritesAnotherMountThroughTheBridgeOverItsTunnel()
    {
        Skip.If(stack.Relay is null, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await stack.TunnelAsync();
        var notes = new MemoryDisk("notes", new Dictionary<string, string> { ["todo.md"] = "milk\n" });
        var call = stack.Relay.Bridge.Mint(BridgeFixtures.Registry((notes, "/notes", null)), BridgeFixtures.Everything, null, null);
        await using var agent = await McpClientManager.CreateAsync(
            "jonas", "fran", "test", [stack.Relay.OwnServers.Resolve(stack.Household, HouseholdServerNames.Sandbox)!], new McpClientHandlers(),
            callTokens: new CallTokens(stack.Keys, TimeProvider.System), ct: cts.Token);

        var result = await agent.Clients.Single().CallToolAsync(new CallToolRequestParams
        {
            Name = "fs_exec",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(""),
                ["command"] = JsonSerializer.SerializeToElement("cat /notes/todo.md && echo eggs > /notes/done.md")
            },
            Meta = new JsonObject
            {
                [VfsBridgeGrant.MetaKey] = new VfsBridgeGrant(call.Token).ToMeta(),
                [ChannelProtocol.ConversationContextMetaKey] = JsonSerializer.SerializeToNode(
                    TestTurns.Of("over-the-tunnel"), ChannelProtocol.SerializerOptions)
            }
        }, cancellationToken: cts.Token);
        var answer = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

        JsonDocument.Parse(answer).RootElement.GetProperty("stdout").GetString().ShouldBe("milk\n", answer);
        notes.Files["done.md"].ShouldBe("eggs\n", answer);
    }

    public enum Ending
    {
        Finished,
        TimedOut,
        Stopped
    }

    // A command killed while its tunnel is down commits nothing, then or later, by whichever change it
    // was making: what it asked of the bridge had not gone out when its daemon went. One left alone makes
    // each once. A whole command at a time, through the launcher, its FUSE daemon and the back-call's port.
    [SkippableTheory]
    [InlineData(Ending.Finished)]
    [InlineData(Ending.TimedOut)]
    [InlineData(Ending.Stopped)]
    public async Task ACommandsChangesWhileItsTunnelIsDown_AreMadeUnlessItIsKilled(Ending ending)
    {
        Skip.If(stack.Relay is null, "Docker is not available");
        var opening = await stack.TunnelAsync();
        await using var agent = await McpClientManager.CreateAsync(
            "jonas", "fran", "test", [opening.Endpoint], new McpClientHandlers(),
            callTokens: new CallTokens(stack.Keys, TimeProvider.System));

        using var stop = new CancellationTokenSource();

        // All at once, each a command of its own with its own daemon, so one pause is enough for them all.
        var commands = new[]
            {
                (Kind: "write", Change: "echo late > /notes/late.md"),
                (Kind: "rename", Change: "mv /notes/todo.md /notes/done.md"),
                (Kind: "delete", Change: "rm /notes/todo.md"),
                (Kind: "action", Change: "/notes/act")
            }
            .Select(command =>
            {
                // The home is one for every case.
                var name = $"{ending}-{command.Kind}";
                var disk = new ActingDisk();
                var registry = new VirtualFileSystemRegistry();
                McpFileSystemDiscovery.Mount(agent.DialledServers, registry, NullLogger.Instance);
                registry.Mount(new FileSystemMount("notes", "/notes", "The notes."), disk.Held());
                var running = new VfsExecTool(registry, stack.Relay.Bridge).RunAsync(
                    "/sandbox",
                    $"cd {SandboxE2EFixture.ContainerWorkspace} && touch {name}-ready && until [ -e {name}-go ]; do sleep 0.1; done; "
                    + $"touch {name}-asking; {command.Change}",
                    ending == Ending.TimedOut ? 10 : 120, BridgeFixtures.WhitelistedIn(TestTurns.Of("over-the-tunnel")), stop.Token);
                return (Name: name, Disk: disk, Running: running);
            })
            .ToList();
        foreach (var (name, _, running) in commands)
        {
            await WrittenAsync($"{name}-ready", running);
        }

        stack.Link.Down = true;
        stack.Link.Cut();
        await Eventually.Until(() => opening.IsPaused, "the relay notices");
        foreach (var (name, _, running) in commands)
        {
            await File.WriteAllTextAsync(Path.Combine(stack.Home.Path, $"{name}-go"), "");
            await WrittenAsync($"{name}-asking", running);
        }

        await Eventually.Settle();
        if (ending == Ending.TimedOut)
        {
            await GoneAsync();
            opening.IsPaused.ShouldBeTrue();
        }
        else if (ending == Ending.Stopped)
        {
            await stop.CancelAsync();
        }

        foreach (var (_, _, running) in commands)
        {
            if (ending == Ending.Stopped)
            {
                await Should.ThrowAsync<OperationCanceledException>(running.WaitAsync(TimeSpan.FromSeconds(15)));
            }

            running.IsCompleted.ShouldBe(ending == Ending.Stopped);
        }

        var before = opening.Resumes;
        stack.Link.Down = false;
        await Eventually.Until(() => opening.Resumes > before, "the tunnel is carried on");

        // Finished or timed out, each is answered; stopped, its daemon goes once its server hears of it.
        if (ending != Ending.Stopped)
        {
            await Task.WhenAll(commands.Select(c => c.Running)).WaitAsync(TimeSpan.FromMinutes(1));
        }

        await GoneAsync();
        await Eventually.Until(() => opening.Outstanding == 0, "nothing is left to arrive");
        await Eventually.Settle();
        foreach (var (name, disk, running) in commands)
        {
            var answer = ending == Ending.Stopped ? "" : (await running).ToJsonString();
            disk.Changes.Count.ShouldBe(ending == Ending.Finished ? 1 : 0, $"{name}: {string.Join(", ", disk.Changes)} {answer}");
            if (ending == Ending.TimedOut)
            {
                answer.ShouldContain("\"timedOut\":true");
                answer.ShouldNotContain("applied");
            }
        }
    }

    // The command says where it has got to in the home it shares with this test.
    private async Task WrittenAsync(string file, Task<JsonNode> running)
    {
        await Eventually.Until(
            () => running.IsCompleted || File.Exists(Path.Combine(stack.Home.Path, file)), $"the command writes {file}");
        running.IsCompleted.ShouldBeFalse(running.IsCompletedSuccessfully ? running.Result.ToJsonString() : running.Exception?.Message);
    }

    // No command's daemon is left. Its unit waits for it, after the command's own end.
    private Task GoneAsync() => Eventually.Until(
        async () =>
        {
            var daemons = await stack.Sandbox.ExecAsync(["sh", "-c", "cat /proc/[0-9]*/comm 2>/dev/null | grep -cx vfs-daemon"]);
            return daemons.Stdout.Trim() == "0";
        },
        "the command and its daemon are gone", TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(500));
}

// What the class's cases share: the hub's side, the link between, and the sandbox at the end of it, up once.
public sealed class TunnelledSandbox : IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";

    // Inside the container, where nothing else listens.
    private const int BridgeBackCall = 7801;

    private readonly RedisFixture _redis = new();
    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private AccountsServer? _accounts;

    // None where Docker is not available, or root would run the commands.
    internal RelayHost? Relay { get; private set; }

    internal CuttableLink Link { get; private set; } = null!;

    internal SigningKeyStore Keys { get; private set; } = null!;

    internal IContainer Sandbox { get; private set; } = null!;

    internal string Household { get; private set; } = "";

    // The home of the sandbox's commands, as this machine sees it.
    internal HostMountDirectory Home { get; } = HostMountDirectory.Claim("mcp-sandbox-home");

    public async Task InitializeAsync()
    {
        if (!OperatingSystem.IsLinux() || SandboxE2EFixture.Uid == 0 || !await DockerAsync())
        {
            return;
        }

        await _redis.InitializeAsync();
        var root = TestHelpers.FindSolutionRoot();
        using var building = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        await CheckoutImages.EnsureAsync(root, E2EImages.McpSandbox, building.Token);

        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = _redis.ConnectionString }
        });
        Household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
        var credential = await _accounts.MintTunnelCredentialAsync(Household, HouseholdServerNames.Sandbox);
        Keys = SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory });
        Relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, _redis.ConnectionString, Keys, new RecordingMetricsPublisher(), on: IPAddress.Any,
            // Longer than a killed command takes to be gone, which its own timeout and its daemon's wait for
            // the bridge both add to: the tunnel is down for all of it.
            tunnel: new TunnelSettings { ResumeWait = TimeSpan.FromMinutes(3) });
        Link = new CuttableLink(Relay.Port, IPAddress.Any);

        Sandbox = TestContainers.Container(E2EImages.McpSandbox.ImageName, "mcp-sandbox-tunnelled")
            .WithBindMount(Home.Path, SandboxE2EFixture.ContainerWorkspace, AccessMode.ReadWrite)
            .AsCompose()
            .WithExtraHost("host.docker.internal", "host-gateway")
            .WithEnvironment("MCP__TUNNEL__HUB", Link.HubFromContainers)
            .WithEnvironment("MCP__TUNNEL__CREDENTIAL", credential.Credential)
            .WithEnvironment("MCP__TUNNEL__SERVERNAME", HouseholdServerNames.Sandbox)
            .WithEnvironment("MCP__TUNNEL__BACKCALLS__vfs-bridge", BridgeBackCall.ToString())
            .WithEnvironment("VFSBRIDGEURL", $"http://127.0.0.1:{BridgeBackCall}{BackCallTargetsRoute}")
            .Build();
        using var starting = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await Sandbox.StartPatientlyAsync(starting.Token);
    }

    // The sandbox's tunnel, once it is open.
    internal async Task<OpenTunnel> TunnelAsync()
    {
        await Eventually.Until(() => Find() is not null, "the sandbox's tunnel opens");
        return Find()!;

        OpenTunnel? Find() => Relay!.Registry.Find(Household, HouseholdServerNames.Sandbox);
    }

    public async Task DisposeAsync()
    {
        // As far as it got: a start that failed left the rest null.
        IAsyncDisposable?[] started = [Sandbox, Link, Relay, _accounts];
        foreach (var one in started.OfType<IAsyncDisposable>())
        {
            await one.DisposeAsync();
        }

        if (_redis.Connection is not null)
        {
            await _redis.DisposeAsync();
        }

        Home.Dispose();
        if (Directory.Exists(_keyDirectory))
        {
            Directory.Delete(_keyDirectory, recursive: true);
        }
    }

    private const string BackCallTargetsRoute = BackCallTargets.BridgeRoute;

    private static async Task<bool> DockerAsync()
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "docker", "version --format {{.Server.Os}}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            })!;
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}