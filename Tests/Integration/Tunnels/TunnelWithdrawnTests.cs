using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Tunnel;
using Domain.Outposts;
using Domain.Security.Signing;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents.Mcp;
using Infrastructure.Tunnels;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Integration.Tunnels;

// A call that its caller gave up while its tunnel was down changes nothing once the tunnel is carried on:
// what had not arrived never does, and what was running is ended. What an end says of it on the wire is
// told in TunnelWireTests.
public class TunnelWithdrawnTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";

    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(15);

    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
    private CuttableLink _link = null!;
    private SigningKeyStore _keys = null!;
    private string _household = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        _household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
        _keys = SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory });
    }

    public async Task DisposeAsync()
    {
        await _link.DisposeAsync();
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    // Sent into the tunnel, not held back ahead of it (ServerLink): a drop just after that wait, or one
    // the relay has not noticed yet, is where a call is when its person stops it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallStoppedBeforeItArrived_NeverRuns(bool unnoticed)
    {
        await StartRelayAsync();
        var credential = (await _accounts.MintTunnelCredentialAsync(_household, "vault")).Credential;
        await using var server = await TunnelledServer.StartAsync(_link.Hub, credential, "vault");
        await Eventually.Until(() => server.IsAdmitted, "the tunnel opens");
        var opening = _relay.Registry.Find(_household, "vault")!;
        await using var agent = await DialAsync(opening);
        var call = Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        await DropAsync(opening, unnoticed);

        var running = CallAsync(agent, "held", stop.Token, ("call", call));
        await Eventually.Settle();
        running.IsCompleted.ShouldBeFalse();
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(running.WaitAsync(_promptly));
        await CarryOnAsync(opening);

        (await CallAsync(agent, "who", CancellationToken.None).WaitAsync(_promptly)).ShouldContain("account");
        await Eventually.Settle();
        HeldTools.Runs(call).ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMachinesCommandStoppedBeforeItArrived_NeverRuns(bool stopped)
    {
        await StartRelayAsync();
        await using var laptop = await StartLaptopAsync();
        var opening = Laptop();
        await using var agent = await DialAsync(opening);
        using var stop = new CancellationTokenSource();
        await DropAsync(opening, unnoticed: true);

        var running = ExecAsync(agent, laptop, "touch ran", stop.Token);
        await Eventually.Settle();
        running.IsCompleted.ShouldBeFalse();
        if (stopped)
        {
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(running.WaitAsync(_promptly));
        }

        await CarryOnAsync(opening);
        if (!stopped)
        {
            await running.WaitAsync(_promptly);
        }

        (await ExecAsync(agent, laptop, "ls", CancellationToken.None).WaitAsync(_promptly)).GetProperty("stdout").GetString()!
            .Contains("ran").ShouldBe(!stopped);
    }

    // Its server cannot hear of the stop until the tunnel is carried on, and ends it there and then, or
    // else when its own wait runs out: everything the command started, not the shell alone.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMachinesRunningCommandStoppedDuringAPause_EndsWithItsWholeTree(bool carriedOn)
    {
        await StartRelayAsync(carriedOn ? null : TimeSpan.FromSeconds(3));
        await using var laptop = await StartLaptopAsync();
        var opening = Laptop();
        await using var agent = await DialAsync(opening);
        using var stop = new CancellationTokenSource();
        var running = ExecAsync(agent, laptop, "sleep 300 & echo $! > child; echo $$ > shell; wait", stop.Token);
        var processes = new[] { await ProcessAsync(laptop, "shell"), await ProcessAsync(laptop, "child") };
        await DropAsync(opening, unnoticed: false);

        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(running.WaitAsync(_promptly));
        await Eventually.Settle();
        processes.ShouldAllBe(p => IsRunning(p));
        if (carriedOn)
        {
            await CarryOnAsync(opening);
        }

        await Eventually.Until(() => !processes.Any(IsRunning), "the command and what it started are gone");
        opening.IsOpen.ShouldBe(carriedOn);
    }

    [Fact]
    public async Task AMachinesCommandWhoseTimeoutPassesDuringAPause_IsEndedThen_AndAnsweredLater()
    {
        await StartRelayAsync();
        await using var laptop = await StartLaptopAsync();
        var opening = Laptop();
        await using var agent = await DialAsync(opening);
        var running = ExecAsync(agent, laptop, "echo $$ > shell; sleep 300", CancellationToken.None, timeoutSeconds: 2);
        var process = await ProcessAsync(laptop, "shell");
        await DropAsync(opening, unnoticed: false);

        await Eventually.Until(() => !IsRunning(process), "its timeout ends it");
        running.IsCompleted.ShouldBeFalse();
        opening.IsPaused.ShouldBeTrue();
        await CarryOnAsync(opening);

        (await running.WaitAsync(_promptly)).GetProperty("timedOut").GetBoolean().ShouldBeTrue();
    }

    public enum Change
    {
        Write,
        Rename,
        Delete,
        Action
    }

    // What a sandbox's daemon asks of the bridge, whose command is killed while the tunnel is down: its
    // connection to the back-call's port is closed, and nothing it asked for may happen afterwards. One
    // whose daemon is still there happens once.
    [Theory]
    [InlineData(Change.Write, true)]
    [InlineData(Change.Rename, true)]
    [InlineData(Change.Delete, true)]
    [InlineData(Change.Action, true)]
    [InlineData(Change.Write, false)]
    [InlineData(Change.Rename, false)]
    [InlineData(Change.Delete, false)]
    [InlineData(Change.Action, false)]
    public async Task AChangeACommandAskedForWhileTheTunnelWasDown_IsMadeUnlessItWasKilled(Change change, bool killed)
    {
        await using var sandbox = await StartSandboxAsync();
        var disk = new ActingDisk();
        var call = Mint(disk);
        await DropAsync(sandbox.Opening, unnoticed: false);
        var (path, body) = change switch
        {
            Change.Write => ("write?path=/notes/late.md&new=true", "late"),
            Change.Rename => ("rename?path=/notes/todo.md&to=/notes/done.md", ""),
            Change.Delete => ("delete?path=/notes/todo.md", ""),
            _ => ("action?path=/notes/act", """{"argv":[]}""")
        };

        using var daemon = await RequestAsync(sandbox.Port, call, path, Encoding.UTF8.GetBytes(body));
        await Eventually.Settle();
        if (killed)
        {
            daemon.Dispose();
            await Eventually.Settle();
        }

        await CarryOnAsync(sandbox.Opening);
        if (!killed)
        {
            (await AnswerAsync(daemon)).ShouldStartWith("HTTP/1.1 200");
        }

        await IdleAsync(sandbox);
        disk.Changes.Count.ShouldBe(killed ? 0 : 1, string.Join(", ", disk.Changes));
    }

    // The same for a file too large to wait in the tunnel. Past what does, it waits in the buffers of the
    // connection between the two, where its end waits behind it: it may all have been written, and the
    // daemon gone, with nothing on this side of the connection to show for it.
    [Theory]
    [InlineData(100_000, true)]
    [InlineData(400_000, true)]
    [InlineData(1_000_000, true)]
    [InlineData(2_500_000, true)]
    [InlineData(5_000_000, true)]
    [InlineData(7_000_000, true)]
    [InlineData(9_000_000, true)]
    [InlineData(12_000_000, true)]
    [InlineData(1_000_000, false)]
    [InlineData(12_000_000, false)]
    public async Task ALargeFileACommandWroteWhileTheTunnelWasDown_IsWrittenUnlessItWasKilled(int size, bool killed)
    {
        await using var sandbox = await StartSandboxAsync();
        var disk = new ActingDisk();
        var call = Mint(disk);
        await DropAsync(sandbox.Opening, unnoticed: false);

        using var daemon = new TcpClient { NoDelay = true };
        await daemon.ConnectAsync(IPAddress.Loopback, sandbox.Port);
        var writing = daemon.GetStream().WriteAsync(
            Request(call, "write?path=/notes/late.bin&new=true", new byte[size])).AsTask();
        await Task.WhenAny(writing, Task.Delay(TimeSpan.FromSeconds(1)));
        if (killed)
        {
            daemon.Dispose();
            await Task.WhenAny(writing);
            await Eventually.Settle();
        }

        await CarryOnAsync(sandbox.Opening);
        if (!killed)
        {
            (await AnswerAsync(daemon)).ShouldStartWith("HTTP/1.1 200");
        }

        await IdleAsync(sandbox);
        disk.Changes.ShouldBe(killed ? [] : ["blob late.bin"]);
        if (!killed)
        {
            disk.Files["late.bin"].Length.ShouldBe(size);
        }
    }

    // Past the bridge's gate, it is being done: it finishes and is in the change log, whether or not its
    // daemon is still there to be answered. And an answer with nobody to take it holds nothing open: the
    // agent's connection for it kept the agent's stop waiting the whole of its 30 s.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeBeingMadeWhenTheTunnelDrops_IsFinishedAndLogged(bool killed)
    {
        await using var sandbox = await StartSandboxAsync();
        var disk = new ActingDisk { Waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var call = Mint(disk);
        using var daemon = await RequestAsync(sandbox.Port, call, "write?path=/notes/late.md&new=true", "late"u8.ToArray());
        await Eventually.Until(() => disk.Reached, "the change is being made");
        await DropAsync(sandbox.Opening, unnoticed: false);
        if (killed)
        {
            // Made only once the agent has been told that its daemon is gone.
            daemon.Dispose();
            await CarryOnAsync(sandbox.Opening);
            await Eventually.Until(() => sandbox.Opening is { OpenStreams: 0, Outstanding: 0 }, "the relay hears of it");
            await Eventually.Settle();
        }

        disk.Waits.SetResult();
        await Eventually.Until(() => disk.Changes.Count == 1, "it is made");
        if (!killed)
        {
            await CarryOnAsync(sandbox.Opening);
            (await AnswerAsync(daemon)).ShouldStartWith("HTTP/1.1 200");
        }

        await IdleAsync(sandbox);
        disk.Changes.ShouldHaveSingleItem();
        call.Changes.ShouldHaveSingleItem().Path.ShouldBe("/notes/late.md");
        await _relay.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
    }

    // The same at the agent's own route, which hears of a client that hangs up as the gateway between the
    // two does not: whichever of them hears, a change past the gate is not given up for it.
    [Fact]
    public async Task AChangeBeingMade_IsNotGivenUpWhenItsRequestIs()
    {
        await StartRelayAsync();
        var disk = new ActingDisk { Waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var call = Mint(disk);
        using var daemon = await RequestAsync(_relay.Port, call, "write?path=/notes/late.md&new=true", "late"u8.ToArray());
        await Eventually.Until(() => disk.Reached, "the change is being made");

        daemon.Dispose();
        await Eventually.Settle();
        disk.Waits.SetResult();

        await Eventually.Until(() => disk.Changes.Count == 1, "it is made");
        await Eventually.Until(() => call.Changes.Count == 1, "and logged");
        call.Changes[0].Status.ShouldBe(VfsChange.Statuses.Applied);
    }

    // ---- what the tests share

    private async Task StartRelayAsync(TimeSpan? wait = null)
    {
        _relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString, _keys, new RecordingMetricsPublisher(),
            tunnel: wait is { } given ? new TunnelSettings { ResumeWait = given } : null);
        _link = new CuttableLink(_relay.Port);
    }

    private async Task<OutpostMachine> StartLaptopAsync()
    {
        var name = OutpostServerName.For("laptop");
        var credential = (await _accounts.MintTunnelCredentialAsync(_household, name)).Credential;
        var laptop = await OutpostMachine.StartAsync(_link.Hub, credential, "laptop", exec: true);
        await Eventually.Until(() => laptop.IsAdmitted && _relay.Registry.Find(_household, name) is not null, "its tunnel opens");
        return laptop;
    }

    private OpenTunnel Laptop() => _relay.Registry.Find(_household, OutpostServerName.For("laptop"))!;

    private sealed record Sandbox(TunnelledServer Server, OpenTunnel Opening, int Port) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            TestPort.Release(Port);
        }
    }

    private async Task<Sandbox> StartSandboxAsync()
    {
        await StartRelayAsync();
        var credential = (await _accounts.MintTunnelCredentialAsync(_household, HouseholdServerNames.Sandbox)).Credential;
        var port = TestPort.GetAvailable();
        var server = await TunnelledServer.StartAsync(
            _link.Hub, credential, HouseholdServerNames.Sandbox,
            new Dictionary<string, int> { [BackCallProtocol.VfsBridge] = port });
        await Eventually.Until(
            () => server.IsAdmitted && _relay.Registry.Find(_household, HouseholdServerNames.Sandbox) is not null, "its tunnel opens");
        return new Sandbox(server, _relay.Registry.Find(_household, HouseholdServerNames.Sandbox)!, port);
    }

    private VfsCall Mint(ActingDisk disk) =>
        _relay.Bridge.Mint(BridgeFixtures.Registry((disk, "/notes", null)), BridgeFixtures.Everything, null, null);

    // Down, and noticed at the relay, or gone silent with neither end told.
    private async Task DropAsync(OpenTunnel opening, bool unnoticed)
    {
        _link.Down = true;
        if (unnoticed)
        {
            _link.Silence();
            return;
        }

        _link.Cut();
        await Eventually.Until(() => opening.IsPaused, "the relay notices");
    }

    private async Task CarryOnAsync(OpenTunnel opening)
    {
        var before = opening.Resumes;
        _link.Down = false;
        _link.Cut();
        await Eventually.Until(() => opening.Resumes > before && opening.IsConnected, "the tunnel is carried on");
    }

    // Every back-call it had has ended, so whatever one of them was to do is done.
    private static async Task IdleAsync(Sandbox sandbox)
    {
        await Eventually.Until(() => sandbox.Opening is { OpenStreams: 0, Outstanding: 0 }, "its back-calls have ended");
        await Eventually.Settle();
    }

    private async Task<McpClientManager> DialAsync(OpenTunnel opening) =>
        await McpClientManager.CreateAsync(
            "jonas", "fran", "test", [opening.OutpostEndpoint], new McpClientHandlers(),
            callTokens: new CallTokens(_keys, TimeProvider.System));

    private static async Task<string> CallAsync(
        McpClientManager agent, string tool, CancellationToken ct, params (string Name, object Value)[] arguments)
    {
        var result = await agent.Clients.Single().CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = arguments.ToDictionary(a => a.Name, a => JsonSerializer.SerializeToElement(a.Value))
        }, cancellationToken: ct);
        return string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
    }

    private static async Task<JsonElement> ExecAsync(
        McpClientManager agent, OutpostMachine machine, string command, CancellationToken ct, int timeoutSeconds = 60)
    {
        var answer = await CallAsync(
            agent, "fs_exec", ct,
            ("path", machine.WorkingDirectory), ("command", command), ("timeoutSeconds", timeoutSeconds));
        return JsonDocument.Parse(answer).RootElement;
    }

    private static async Task<int> ProcessAsync(OutpostMachine machine, string file)
    {
        var path = Path.Combine(machine.WorkingDirectory, file);
        await Eventually.Until(
            () => File.Exists(path) && File.ReadAllText(path).EndsWith('\n'), $"the command writes {file}");
        return int.Parse(await File.ReadAllTextAsync(path), CultureInfo.InvariantCulture);
    }

    // One that has ended and that nobody has waited for yet is still listed, as a zombie.
    private static bool IsRunning(int process)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{process}/stat");
            return stat[(stat.LastIndexOf(')') + 2)..][0] != 'Z';
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task<TcpClient> RequestAsync(int port, VfsCall call, string operation, byte[] body)
    {
        var daemon = new TcpClient { NoDelay = true };
        await daemon.ConnectAsync(IPAddress.Loopback, port);
        await daemon.GetStream().WriteAsync(Request(call, operation, body));
        return daemon;
    }

    // As the daemon writes one: a request of its own, with its length ahead of it.
    private static byte[] Request(VfsCall call, string operation, byte[] body) =>
    [
        .. Encoding.ASCII.GetBytes(
            $"POST {BackCallTargets.BridgeRoute}/{operation} HTTP/1.1\r\nHost: bridge\r\nAuthorization: Bearer {call.Token}\r\n"
            + $"Connection: close\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n"),
        .. body
    ];

    private static async Task<string> AnswerAsync(TcpClient daemon)
    {
        using var reader = new StreamReader(daemon.GetStream());
        return await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }
}