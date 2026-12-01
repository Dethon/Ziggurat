using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Accounts.Commands;
using Domain.DTOs.Admin;
using Domain.DTOs.Metrics;
using Domain.DTOs.Tunnel;
using Domain.Security.Signing;
using Infrastructure.Tunnels;
using Mcp.Hosting.Tunnel;
using Microsoft.Extensions.Logging;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

using static Tests.Integration.Tunnels.TunnelFrames;

namespace Tests.Integration.Tunnels;

// Who may carry a tunnel on, and what ends one that is waiting to be. A paused tunnel still holds a
// household's calls and whatever they carry, so it is given to nobody but the very server that had it,
// still allowed to have it, and a pause keeps nothing open that would otherwise have been closed.
public class TunnelResumeTrustTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";
    private const string ServerName = "vault";
    private const string EchoTag = "echo";

    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(15);

    private readonly RecordingMetricsPublisher _metrics = new();
    private readonly CapturingLoggerProvider _logs = new(LogLevel.Trace);
    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private Func<Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>> _verdict = ask => ask();
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
    private string _household = null!;
    private string _credentialId = null!;
    private string _credential = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        // Not the home, which is never suspended.
        await _accounts.MintOperatorAsync("Fran");
        _household = await _accounts.SeedHouseholdAsync("Casa");
        (_credentialId, _credential) = await MintAsync(_household, ServerName);
        _relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString,
            SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory }), _metrics,
            logs: _logs, verdict: ask => _verdict(ask));
    }

    public async Task DisposeAsync()
    {
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    // Each of these is a valid open by the same server, which is what replaces a server's tunnel, and
    // none of them is the server that had it.
    [Theory]
    [InlineData("an id that is nobody's")]
    [InlineData("another credential of the same server")]
    [InlineData("a household that has become the home, or no longer is")]
    public async Task TheSameServerWithAnythingElseDifferent_IsGivenANewTunnel(string different)
    {
        var (id, tunnel) = await PausedAsync();
        var credential = _credential;
        switch (different)
        {
            case "an id that is nobody's":
                id = new string('0', 64);
                break;
            case "another credential of the same server":
                (_, credential) = await MintAsync(_household, ServerName);
                break;
            default:
                _verdict = async ask =>
                {
                    var answer = (await (await ask()).Content.ReadFromJsonAsync<TunnelCredentialVerified>())!;
                    return Answer(HttpStatusCode.OK, answer with { Home = !answer.Home });
                };
                break;
        }

        await using var other = await ResumeAsync(id, credential: credential);

        (await other.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("admitted");
        await tunnel.Completion.WaitAsync(_promptly);
        tunnel.Reason.ShouldBe(TunnelProtocol.Replaced);
        await Eventually.Until(
            () => _relay.Registry.Find(_household, ServerName) is { } now && now.Generation > tunnel.Generation,
            "the new tunnel takes its place");
    }

    // And none of these is the server at all, whatever id it says: the tunnel is left as it was, and the
    // server that has it still carries it on.
    [Theory]
    [InlineData("another server of the household", "admitted")]
    [InlineData("another household's server of the same name", "admitted")]
    [InlineData("its credential, claiming another name", nameof(TunnelCredentialRefusal.AnotherServer))]
    [InlineData("a credential that is nobody's", nameof(TunnelCredentialRefusal.Unknown))]
    public async Task AnotherServerThatSaysItsId_ChangesNothing(string who, string answered)
    {
        var (id, tunnel) = await PausedAsync();
        var (credential, name) = who switch
        {
            "another server of the household" => ((await MintAsync(_household, "library")).Credential, "library"),
            "another household's server of the same name" =>
                ((await MintAsync(await _accounts.SeedHouseholdAsync("Ana"), ServerName)).Credential, ServerName),
            "its credential, claiming another name" => (_credential, "library"),
            _ => ("nobody's", ServerName)
        };

        await using var other = await ResumeAsync(id, credential: credential, name: name, attempt: 50);

        if (answered == "admitted")
        {
            (await other.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe(answered);
        }
        else
        {
            (await other.ClosedAsync()).ShouldBe(answered);
            await Eventually.Until(
                () => _metrics.Published.OfType<ErrorEvent>().Any(e =>
                    e.ErrorType == TunnelRelay.RefusedErrorType && e.Message.Contains(answered)),
                "the refusal is reported as any is");
        }

        await IsStillCarriedOnAsync(id, tunnel);
    }

    public enum Ended
    {
        Revoked,
        Suspended
    }

    [Theory]
    [InlineData(Ended.Revoked)]
    [InlineData(Ended.Suspended)]
    public async Task APausedTunnel_IsClosedAtOnce(Ended how)
    {
        var (id, tunnel) = await PausedAsync();

        await EndAsync(how);

        await tunnel.Completion.WaitAsync(_promptly);
        tunnel.Closed.IsCancellationRequested.ShouldBeTrue();
        tunnel.Reason.ShouldBe(how.ToString());
        _relay.Registry.Open.ShouldBeEmpty();
        await using var late = await ResumeAsync(id);
        (await late.ClosedAsync()).ShouldBe(how.ToString());
        _relay.Registry.Open.ShouldBeEmpty();
    }

    // The accounts service has said yes, and then the credential ends, before the relay has the answer,
    // or while it waits for the server to say which tunnel it is carrying on. It is announced once, to
    // whoever listens then: neither the tunnel that was waiting nor a new one in its place may come of a
    // yes from before it.
    [Theory]
    [InlineData(Ended.Revoked, true)]
    [InlineData(Ended.Suspended, true)]
    [InlineData(Ended.Revoked, false)]
    [InlineData(Ended.Suspended, false)]
    public async Task ACredentialThatEndsWhileItsTunnelIsBeingCarriedOn_OpensNothing(Ended how, bool beforeTheAnswer)
    {
        var (id, tunnel) = await PausedAsync();
        var (asked, release) = HoldTheNextVerdict(holds: beforeTheAnswer);
        await using var resuming = await ResumeAsync(id, says: false);
        await asked.WaitAsync(_promptly);

        await EndAsync(how);
        await tunnel.Completion.WaitAsync(_promptly);
        release();
        await SayAsync(resuming, id);

        (await resuming.ClosedAsync()).ShouldBe(how.ToString());
        _relay.Registry.Open.ShouldBeEmpty();
    }

    // The same of a server that opens a tunnel and has none to carry on: the moment between the accounts
    // service's yes and the tunnel being there to be closed.
    [Theory]
    [InlineData(Ended.Revoked)]
    [InlineData(Ended.Suspended)]
    public async Task ACredentialThatEndsWhileItsTunnelIsBeingOpened_OpensNothing(Ended how)
    {
        var (asked, release) = HoldTheNextVerdict(holds: true);
        await using var opening = await TunnelPeer.DialAsync(_relay, _credential, ServerName, offers: "2");
        await asked.WaitAsync(_promptly);

        await EndAsync(how);
        await Eventually.Until(() => _relay.Registry.AnAdmissionHasEnded, "the relay hears of it");
        release();

        (await opening.ClosedAsync()).ShouldBe(how.ToString());
        _relay.Registry.Open.ShouldBeEmpty();
    }

    // The announcement may never arrive, and then a server that comes back is the first the relay hears
    // of it. Only the credential the tunnel was opened with says anything about that tunnel, and one
    // that is merely not the claimed server's is as good as it ever was.
    [Theory]
    [InlineData(TunnelCredentialRefusal.Revoked, true)]
    [InlineData(TunnelCredentialRefusal.Suspended, true)]
    [InlineData(TunnelCredentialRefusal.Unknown, true)]
    [InlineData(TunnelCredentialRefusal.AnotherServer, false)]
    public async Task ARefusedCredential_ClosesOnlyTheTunnelItOpened(TunnelCredentialRefusal refusal, bool closes)
    {
        var (id, tunnel) = await PausedAsync();
        _verdict = _ => Task.FromResult(Answer(HttpStatusCode.NotFound, new TunnelCredentialRefused(refusal, _household)));

        await using (var another = await ResumeAsync(id, credential: "another"))
        {
            (await another.ClosedAsync()).ShouldBe(refusal.ToString());
        }

        tunnel.IsPaused.ShouldBeTrue("another credential's refusal says nothing about this tunnel");
        await using (var refused = await ResumeAsync(id))
        {
            (await refused.ClosedAsync()).ShouldBe(refusal.ToString());
        }

        if (closes)
        {
            await tunnel.Completion.WaitAsync(_promptly);
            tunnel.Reason.ShouldBe(refusal.ToString());
            _relay.Registry.Open.ShouldBeEmpty();
        }
        else
        {
            _verdict = ask => ask();
            await IsStillCarriedOnAsync(id, tunnel);
        }
    }

    // That the accounts service cannot say is no refusal: the tunnel waits, the server goes on trying as
    // often as any that may be carried on, and once it can say, the call that was running goes on.
    [Fact]
    public async Task WhileTheAccountsServiceDoesNotAnswer_ATunnelWaits_AndIsThenCarriedOn()
    {
        await using var link = new CuttableLink(_relay.Port);
        await using var echo = new EchoListener();
        await using var server = await TunnelledServer.StartAsync(
            link.Hub, _credential, ServerName, elsewhere: new Dictionary<string, int> { [EchoTag] = echo.Port });
        var tunnel = await OpenAsync();
        await using var stream = await tunnel.OpenStreamAsync(EchoTag, CancellationToken.None);
        await stream.WriteAsync("before"u8.ToArray());
        await ReadAsync(stream, "before");
        _verdict = _ => throw new HttpRequestException("down");
        var made = link.Made;

        link.Cut();
        await Eventually.Until(() => link.Made >= made + 4, "the server goes on trying");
        tunnel.IsPaused.ShouldBeTrue();
        _verdict = ask => ask();

        await stream.WriteAsync("after"u8.ToArray());
        await ReadAsync(stream, "after");
        _relay.Registry.Find(_household, ServerName).ShouldBeSameAs(tunnel);
    }

    // What the other end says on purpose ends a tunnel at once, at either end.
    public static TheoryData<string> Endings =>
    [
        TunnelProtocol.Replaced, TunnelProtocol.Revoked, TunnelProtocol.Suspended, TunnelProtocol.Restarting,
        TunnelProtocol.Stopping, TunnelProtocol.Violated, nameof(TunnelCredentialRefusal.Unknown),
        nameof(TunnelCredentialRefusal.AnotherServer)
    ];

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task AReasonGivenOnPurpose_EndsTheTunnelAtTheRelay(string reason)
    {
        await using var server = await OpenedAsync();
        var tunnel = await OpenAsync();

        await server.CloseAsync(WebSocketCloseStatus.NormalClosure, reason);

        await tunnel.Completion.WaitAsync(_promptly);
        tunnel.Reason.ShouldBe(reason);
        await Eventually.Until(() => _relay.Registry.Open.Count == 0, "the tunnel is let go");
    }

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task AReasonGivenOnPurpose_EndsTheTunnelAtTheServer(string reason)
    {
        await using var echo = new EchoListener();
        await using var hub = await TunnelHub.StartAsync();
        await using var server = await StartAsync(hub, echo);
        await using (var first = await hub.AcceptAsync())
        {
            await EchoedAsync(first, new string('a', 64));
            await first.CloseAsync(WebSocketCloseStatus.NormalClosure, reason);
        }

        await using var second = await hub.AcceptAsync();
        second.Resumes.ShouldBe("", "there is nothing to carry on");
        await Eventually.Until(() => echo.Open == 0, "its streams end at the server");
    }

    // Said to a server that asks to carry its tunnel on, it ends the one it was asking for.
    [Fact]
    public async Task AServerRefusedAsItAsks_EndsTheTunnelItAskedFor()
    {
        await using var echo = new EchoListener();
        await using var hub = await TunnelHub.StartAsync();
        await using var server = await StartAsync(hub, echo);
        await using (var first = await hub.AcceptAsync())
        {
            await EchoedAsync(first, new string('a', 64));
        }

        await using (var asking = await hub.AcceptAsync())
        {
            asking.Resumes.ShouldBe("1");
            echo.Open.ShouldBe(1);
            await asking.CloseAsync(WebSocketCloseStatus.PolicyViolation, TunnelProtocol.Revoked);
        }

        await using var next = await hub.AcceptAsync();
        next.Resumes.ShouldBe("");
        await Eventually.Until(() => echo.Open == 0, "its streams end at the server");
    }

    // A server that was killed and started again never had the id: it opens a new tunnel, which replaces
    // the one waiting at once, and nothing that was on its way to the old process reaches the new.
    [Fact]
    public async Task AServerThatWasKilledAndStartedAgain_ReplacesItsTunnel_AndIsSentNothingOfIt()
    {
        await using var link = new CuttableLink(_relay.Port);
        await using var before = new EchoListener();
        await using var killed = await TunnelledServer.StartAsync(
            link.Hub, _credential, ServerName, elsewhere: new Dictionary<string, int> { [EchoTag] = before.Port });
        var tunnel = await OpenAsync();
        await using var stream = await tunnel.OpenStreamAsync(EchoTag, CancellationToken.None);
        await stream.WriteAsync("before"u8.ToArray());
        await ReadAsync(stream, "before");

        // Nothing it says as it goes arrives.
        link.Down = true;
        link.Cut();
        await Eventually.Until(() => tunnel.IsPaused, "the relay waits for it");
        await killed.DisposeAsync();
        await stream.WriteAsync("on its way"u8.ToArray());
        await using var after = new EchoListener();
        await using var started = await TunnelledServer.StartAsync(
            _relay.Hub, _credential, ServerName, elsewhere: new Dictionary<string, int> { [EchoTag] = after.Port });

        await tunnel.Completion.WaitAsync(_promptly);
        tunnel.Reason.ShouldBe(TunnelProtocol.Replaced);
        await Should.ThrowAsync<IOException>(stream.ReadAsync(new byte[1]).AsTask().WaitAsync(_promptly));
        await Eventually.Until(
            () => _relay.Registry.Find(_household, ServerName) is { } now && now.Generation > tunnel.Generation,
            "its new tunnel is there");
        await using var fresh = await _relay.Registry.Find(_household, ServerName)!.OpenStreamAsync(EchoTag, CancellationToken.None);
        await fresh.WriteAsync("new"u8.ToArray());
        await ReadAsync(fresh, "new");
        after.Open.ShouldBe(1, "only what the new tunnel opened");
    }

    // What does not say all that it must is no resume, and is closed with nothing touched.
    [Theory]
    [InlineData("""{"type":"resume","id":"ID","attempt":1}""")]
    [InlineData("""{"type":"resume","id":"ID","received":0}""")]
    [InlineData("""{"type":"resume","received":0,"attempt":1}""")]
    [InlineData("""{"type":"resume","id":null,"received":0,"attempt":1}""")]
    [InlineData("""{"type":"resume","id":"ID","received":"all","attempt":1}""")]
    [InlineData("""{"type":"resume","id":"ID","received":null,"attempt":1}""")]
    [InlineData("""{"type":"resume","id":"ID","received":1.5,"attempt":1}""")]
    [InlineData("""{"type":"resume","id":"ID","received":99999999999999999999,"attempt":1}""")]
    public async Task AResumeThatDoesNotRead_TouchesNoTunnel(string says)
    {
        var (id, tunnel) = await PausedAsync();

        await using (var asking = await ResumeAsync(id, says: false))
        {
            await asking.SendAsync(says.Replace("ID", id));
            (await asking.ClosedAsync()).ShouldBe(TunnelProtocol.NotResumed);
        }

        await IsStillCarriedOnAsync(id, tunnel);
    }

    // A count the server cannot have reached leaves nothing that can be carried on correctly, so it is
    // given a new tunnel. It had the open and has acknowledged it.
    [Theory]
    [InlineData(-1)]
    [InlineData(long.MinValue)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(long.MaxValue)]
    public async Task AResumeWithACountThatCannotBe_IsGivenANewTunnel(long received)
    {
        await using var first = await OpenedAsync();
        var tunnel = await OpenAsync();
        await using var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        (await first.FrameAsync()).Frame.ShouldBe(Open);
        await first.SendAsync(Ack, 0, [0, 0, 0, 0, 0, 0, 0, 1]);
        // Something that is answered, so the ack before it has been read.
        await first.SendAsync(Open, 2, "nothing"u8.ToArray());
        (await first.FrameAsync()).Frame.ShouldBe(Reset);
        await first.DisposeAsync();

        // Two messages were sent: the open and the reset.
        await using var asking = await ResumeAsync(first.Id, received: received == 2 ? 3 : received);

        (await asking.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("admitted");
        await tunnel.Completion.WaitAsync(_promptly);
        tunnel.Reason.ShouldBe(TunnelProtocol.Replaced);
        await Should.ThrowAsync<IOException>(stream.ReadAsync(new byte[1]).AsTask().WaitAsync(_promptly));
    }

    // And the same of what a relay says: the server gives that tunnel up, and opens a new one.
    [Theory]
    [InlineData("-1")]
    [InlineData("99")]
    [InlineData("9223372036854775807")]
    public async Task AnAnswerWithACountThatCannotBe_MakesTheServerStartAgain(string received)
    {
        await using var echo = new EchoListener();
        await using var hub = await TunnelHub.StartAsync();
        await using var server = await StartAsync(hub, echo);
        await using (var first = await hub.AcceptAsync())
        {
            await EchoedAsync(first, new string('a', 64));
        }

        await using (var asking = await hub.AcceptAsync())
        {
            asking.Resumes.ShouldBe("1");
            await asking.SendAsync($$"""{"type":"resumed","received":{{received}}}""");

            await using var next = await hub.AcceptAsync();
            next.Resumes.ShouldBe("");
            await Eventually.Until(() => echo.Open == 0, "its streams end at the server");
        }
    }

    [Fact]
    public async Task AnAgentThatStops_ClosesItsPausedTunnels_AndIsNotHeldUp()
    {
        var (_, tunnel) = await PausedAsync();
        await using var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);

        await _relay.DisposeAsync().AsTask().WaitAsync(_promptly);

        await tunnel.Completion.WaitAsync(_promptly);
        tunnel.Reason.ShouldBe(TunnelProtocol.Restarting);
        await Should.ThrowAsync<IOException>(stream.ReadAsync(new byte[1]).AsTask().WaitAsync(_promptly));
    }

    // Two ways to the same moment: something closes the tunnel just as it is carried on. Whichever is
    // first, it has closed when both are done, and the connection it was being carried on over with it.
    [Fact]
    public async Task ATunnelClosedAsItIsCarriedOn_EndsClosed_WithItsConnection()
    {
        for (var i = 0; i < 40; i++)
        {
            await using var mux = new TunnelMux(
                TunnelEnd.Relay, new ResumeGrant("an id", TimeSpan.FromMinutes(1)), (_, _) => Task.CompletedTask);
            var (first, firstPeer) = await SocketsAsync();
            var running = mux.RunAsync(new TunnelSocket(first), null, CancellationToken.None);
            firstPeer.Abort();
            await running.WaitAsync(_promptly);
            var (second, secondPeer) = await SocketsAsync();
            await using var back = new TunnelPeer(secondPeer);
            using var together = new Barrier(2);

            var closing = Task.Run(async () =>
            {
                together.SignalAndWait();
                await mux.CloseAsync(WebSocketCloseStatus.PolicyViolation, TunnelProtocol.Revoked);
            });
            var resuming = Task.Run(async () =>
            {
                together.SignalAndWait();
                return await mux.ResumeAsync(new TunnelSocket(second), 0, 1, answers: true, CancellationToken.None);
            });

            await closing.WaitAsync(_promptly);
            if (await resuming.WaitAsync(_promptly) is Resumption.CarriedOn carriedOn)
            {
                await carriedOn.Running.WaitAsync(_promptly);
            }

            await mux.Completion.WaitAsync(_promptly);
            mux.IsPaused.ShouldBeFalse($"round {i}");
        }
    }

    // It is all a connection needs besides the credential, so it is nowhere that is kept or passed on.
    [Fact]
    public async Task TheIdATunnelIsCarriedOnBy_IsWrittenNowhere()
    {
        var (id, tunnel) = await PausedAsync();
        await IsStillCarriedOnAsync(id, tunnel);
        await using (var refused = await ResumeAsync(id, credential: "nobody's"))
        {
            await refused.ClosedAsync();
        }

        await using (var unread = await ResumeAsync(id, says: false))
        {
            await unread.SendAsync($$"""{"type":"resume","id":"{{id}}","received":"x"}""");
            await unread.ClosedAsync();
        }

        await EndAsync(Ended.Revoked);
        await tunnel.Completion.WaitAsync(_promptly);

        var serverId = new string('e', 64);
        var serverLogs = new CapturingLoggerProvider(LogLevel.Trace);
        await using var echo = new EchoListener();
        await using var hub = await TunnelHub.StartAsync();
        await using (await TunnelledServer.StartAsync(
                         hub.Address, "a credential", ServerName, logs: serverLogs,
                         elsewhere: new Dictionary<string, int> { [EchoTag] = echo.Port }))
        {
            await using (var first = await hub.AcceptAsync())
            {
                await EchoedAsync(first, serverId);
            }

            await using var asking = await hub.AcceptAsync();
            (await asking.ControlAsync()).ShouldNotBeNull()["id"]!.GetValue<string>().ShouldBe(serverId);
            await asking.SendAsync("""{"type":"resumed","received":99}""");
            await using var next = await hub.AcceptAsync();
        }

        id.ShouldMatch("^[0-9A-F]{64}$", "256 bits");
        _logs.Messages.ShouldNotBeEmpty();
        _logs.Messages.ShouldAllBe(m => !m.Contains(id, StringComparison.OrdinalIgnoreCase));
        _metrics.Published.Select(m => m.ToString()!).ShouldAllBe(m => !m.Contains(id, StringComparison.OrdinalIgnoreCase));
        serverLogs.Messages.ShouldContain(m => m.Contains("dropped"));
        serverLogs.Messages.ShouldAllBe(m => !m.Contains(serverId));
        hub.Requests.Count.ShouldBeGreaterThanOrEqualTo(3);
        hub.Requests.ShouldAllBe(r => !r.Contains(serverId));
    }

    // ---- what the tests share

    private async Task<(string Id, string Credential)> MintAsync(string household, string name)
    {
        var minted = await _accounts.MintTunnelCredentialAsync(household, name);
        return (minted.Id, minted.Credential);
    }

    private async Task EndAsync(Ended how)
    {
        if (how == Ended.Revoked)
        {
            (await _accounts.RunAsync(AccountsCommand.RevokeTunnelCredential, "--id", _credentialId)).Exit.ShouldBe(0);
            return;
        }

        var admin = _accounts.Admin(await _accounts.MintSessionAsync((await _accounts.MintOperatorAsync("Operator")).UserId));
        (await admin.PutAsync(AdminProtocol.Suspension(_household), new HouseholdSuspension(true))).StatusCode
            .ShouldBe(HttpStatusCode.OK);
    }

    // The next verdict is asked for and answered, and then either kept from the relay until it is
    // released, or handed to it at once.
    private (Task Asked, Action Release) HoldTheNextVerdict(bool holds)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _verdict = async ask =>
        {
            _verdict = again => again();
            var answer = await ask();
            asked.SetResult();
            if (holds)
            {
                await released.Task;
            }

            return answer;
        };
        return (asked.Task, () => released.TrySetResult());
    }

    private static HttpResponseMessage Answer<T>(HttpStatusCode status, T body) =>
        new(status) { Content = JsonContent.Create(body) };

    private async Task<OpenTunnel> OpenAsync()
    {
        await Eventually.Until(() => _relay.Registry.Find(_household, ServerName) is not null, "the tunnel opens");
        return _relay.Registry.Find(_household, ServerName)!;
    }

    private async Task<TunnelPeer> OpenedAsync()
    {
        var server = await TunnelPeer.DialAsync(_relay, _credential, ServerName, offers: "2");
        server.Id = (await server.ControlAsync()).ShouldNotBeNull()["resume"]!["id"]!.GetValue<string>();
        return server;
    }

    private async Task<(string Id, OpenTunnel Tunnel)> PausedAsync()
    {
        await using var server = await OpenedAsync();
        var tunnel = await OpenAsync();
        await server.DisposeAsync();
        await Eventually.Until(() => tunnel.IsPaused, "the tunnel is paused");
        return (server.Id, tunnel);
    }

    private async Task<TunnelPeer> ResumeAsync(
        string id, string? credential = null, string name = ServerName, long received = 0, long attempt = 1, bool says = true)
    {
        var server = await TunnelPeer.DialAsync(_relay, credential ?? _credential, name, offers: "2", resumes: true);
        if (says)
        {
            await SayAsync(server, id, received, attempt);
        }

        return server;
    }

    private static Task SayAsync(TunnelPeer server, string id, long received = 0, long attempt = 1) =>
        server.SendAsync(new JsonObject
        {
            ["type"] = "resume", ["id"] = id, ["received"] = received, ["attempt"] = attempt
        }.ToJsonString());

    private async Task IsStillCarriedOnAsync(string id, OpenTunnel tunnel)
    {
        tunnel.IsPaused.ShouldBeTrue();
        await using var server = await ResumeAsync(id, attempt: 100);
        (await server.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resumed");
        await using var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        (await server.FrameAsync()).Frame.ShouldBe(Open);
        _relay.Registry.Find(_household, ServerName).ShouldBeSameAs(tunnel);
    }

    private static Task<TunnelledServer> StartAsync(TunnelHub hub, EchoListener echo) =>
        TunnelledServer.StartAsync(
            hub.Address, "a credential", ServerName,
            elsewhere: new Dictionary<string, int> { [EchoTag] = echo.Port });

    // Admits a server with a tunnel it may carry on, and has a stream of it open.
    private static async Task EchoedAsync(TunnelPeer relay, string id)
    {
        await relay.SendAsync(new JsonObject
        {
            ["type"] = "admitted", ["tenantId"] = "casa", ["serverName"] = ServerName,
            ["audience"] = "vault.casa.tunnel", ["keys"] = """{"keys":[]}""",
            ["resume"] = new JsonObject { ["id"] = id, ["wait"] = "00:10:00" }
        }.ToJsonString());
        await relay.SendAsync(Open, 1, Encoding.UTF8.GetBytes(EchoTag));
        await relay.SendAsync(Data, 1, "here"u8.ToArray());
        Encoding.UTF8.GetString((await relay.FrameAsync()).Payload).ShouldBe("here");
    }

    private static async Task ReadAsync(TunnelStream stream, string expected)
    {
        var read = new byte[expected.Length];
        await stream.ReadExactlyAsync(read).AsTask().WaitAsync(_promptly);
        Encoding.UTF8.GetString(read).ShouldBe(expected);
    }

    private static async Task<(WebSocket Relay, WebSocket Server)> SocketsAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = new TcpClient();
        var accepting = listener.AcceptTcpClientAsync();
        await server.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        return (
            WebSocket.CreateFromStream((await accepting).GetStream(), new WebSocketCreationOptions { IsServer = true }),
            WebSocket.CreateFromStream(server.GetStream(), new WebSocketCreationOptions { IsServer = false }));
    }
}