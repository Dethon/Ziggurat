using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Domain.DTOs.Tunnel;
using Domain.Security.Signing;
using Infrastructure.Tunnels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Xunit.Abstractions;

namespace Tests.Integration.Tunnels;

// One tunnel carrying everything it ever carries at once — requests and answers of every size, streams
// used both ways, streams given up partway, the server's own back-calls — while its connection is cut at
// random, partway through messages and in the middle of carrying it on as much as anywhere. Whatever
// the cuts, every byte arrives once and in order, no request is made twice, and all of it ends: what
// this is most likely to find is two ends each waiting for the other.
//
// What each worker does follows from its seed. When the cuts land does not, since they race everything
// else, so a seed that failed is worth running many times: TUNNEL_SEEDS=<first>-<last> runs those. One
// is run unasked, since each is some eight seconds of traffic at full speed; a change to the tunnel is worth many.
public class TunnelRandomCutsTests(RedisFixture redis, ITestOutputHelper output)
    : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";
    private const string ServerName = "voice";
    private const string HttpTag = "chat";
    private const string EchoTag = "echo";

    // Enough at once that every kind of traffic is in flight at every cut, and no more: each worker runs at
    // full speed for as long as the cuts take, so eight were twice the cores for the same cuts.
    private const int Workers = 4;

    // Everything goes on until there have been this many: how long that takes is the machine's affair. Each
    // is some second of the workers' traffic at full speed, so a routine run takes eight; a change to the
    // tunnel is worth more seeds (TUNNEL_SEEDS) rather than more cuts of one.
    private const int Cuts = 8;

    private static readonly TimeSpan _allOfIt = TimeSpan.FromMinutes(2);

    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private readonly ConcurrentDictionary<string, int> _served = new();
    private readonly EchoListener _echo = new();
    private readonly int _lemonade = TestPort.GetAvailable();
    private readonly int _listener = TestPort.GetAvailable();
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
    private CuttableLink _link = null!;
    private TunnelledServer _server = null!;
    private OpenTunnel _opening = null!;
    private int _cuts;
    private int _steps;
    private HttpClient _toServer = null!;
    private HttpClient _toDeployment = null!;

    public static TheoryData<int> Seeds
    {
        get
        {
            var range = (Environment.GetEnvironmentVariable("TUNNEL_SEEDS") ?? "1")
                .Split('-').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToList();
            return [.. Enumerable.Range(range[0], range[^1] - range[0] + 1)];
        }
    }

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        var household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
        _relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString,
            SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory }), new RecordingMetricsPublisher(),
            audio: ServeAsync,
            tunnel: new TunnelSettings
            {
                ResumableKeepAlive = TimeSpan.FromMilliseconds(500),
                ResumableKeepAliveTimeout = TimeSpan.FromSeconds(2)
            });
        _link = new CuttableLink(_relay.Port);
        _server = await TunnelledServer.StartAsync(
            _link.Hub,
            (await _accounts.MintTunnelCredentialAsync(household, ServerName)).Credential,
            ServerName,
            backCalls: new Dictionary<string, int> { [BackCallProtocol.Lemonade] = _lemonade },
            listeners: new Dictionary<string, int> { [HttpTag] = _listener },
            elsewhere: new Dictionary<string, int> { [EchoTag] = _echo.Port },
            routes: app => app.MapPost("/serve", ServeAsync),
            tunnel: settings => settings with
            {
                KeepAlive = TimeSpan.FromMilliseconds(500),
                KeepAliveTimeout = TimeSpan.FromSeconds(2)
            });
        await Eventually.Until(
            () => _relay.Registry.Find(household, ServerName) is not null && _server.IsAdmitted, "the tunnel opens");
        _opening = _relay.Registry.Find(household, ServerName)!;
        // Through the opening itself, which carries a new request through a pause as it does an old one:
        // what asks for the server each time is told that it is not there.
        _toServer = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) => await _opening.OpenStreamAsync(HttpTag, ct)
        })
        {
            BaseAddress = new Uri("http://voice.tunnel"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        _toDeployment = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{_lemonade}"),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task DisposeAsync()
    {
        _toServer.Dispose();
        _toDeployment.Dispose();
        await _server.DisposeAsync();
        await _link.DisposeAsync();
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        await _echo.DisposeAsync();
        TestPort.Release(_lemonade);
        TestPort.Release(_listener);
        Directory.Delete(_keyDirectory, recursive: true);
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task EverythingArrivesOnceAndInOrder_HoweverTheConnectionIsCut(int seed)
    {
        using var cutting = new CancellationTokenSource();
        var cuts = CutAsync(new Random(seed), cutting.Token);
        var workers = Enumerable.Range(1, Workers)
            .Select(worker => Task.Run(() => WorkAsync(new Random(seed * 1000 + worker))))
            .ToList();

        try
        {
            await Task.WhenAll(workers).WaitAsync(_allOfIt);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Seed {seed}: {workers.Count(w => !w.IsCompleted)} of {Workers} workers still running, "
                + $"{_opening.OpenStreams} streams open at the relay, paused: {_opening.IsPaused}, "
                + $"connections made: {_link.Made}, cuts: {_cuts}, steps: {_steps}",
                ex);
        }
        finally
        {
            await cutting.CancelAsync();
            await cuts;
            output.WriteLine(
                $"Seed {seed}: {_cuts} cuts, {_link.Made} connections, {_steps} steps, {_served.Count} requests");
        }

        _served.Values.ShouldAllBe(times => times == 1);
        _opening.IsOpen.ShouldBeTrue("the tunnel it began with is the one it ended with");
        await Eventually.Until(() => _echo.Open == 0, $"every stream given up on ends at the server (seed {seed})");
    }

    // Close enough together that some land while the tunnel is being carried on, and far enough apart
    // that most of it is carried.
    private async Task CutAsync(Random random, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(random.Next(1, 250), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            switch (random.Next(20))
            {
                case 0:
                    _link.Silence();
                    break;
                case < 8:
                    _link.Cut();
                    break;
                default:
                    _link.CutAfter(random.Next(0, 400_000));
                    break;
            }

            Interlocked.Increment(ref _cuts);
        }
    }

    private async Task WorkAsync(Random random)
    {
        while (Volatile.Read(ref _cuts) < Cuts)
        {
            Interlocked.Increment(ref _steps);
            switch (random.Next(4))
            {
                case 0:
                    await RequestAsync(random, _toServer, "/serve");
                    break;
                case 1:
                    await RequestAsync(random, _toDeployment, "/v1/audio/speech");
                    break;
                case 2:
                    await EchoAsync(random, givesUp: false);
                    break;
                default:
                    await EchoAsync(random, givesUp: true);
                    break;
            }
        }
    }

    // A request that says what it is, whose server hashes it, counts it and answers with as much as it
    // was asked for.
    private static async Task RequestAsync(Random random, HttpClient client, string path)
    {
        var body = Bytes(random, 1_500_000);
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Content = new ByteArrayContent(body);
        request.Headers.Add("X-Call", Guid.NewGuid().ToString("N"));
        var (answerSeed, answerLength) = (random.Next(), random.Next(0, 1_500_000));
        request.Headers.Add("X-Answer", $"{answerSeed}/{answerLength}");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.IsSuccessStatusCode.ShouldBeTrue($"{path} answered {(int)response.StatusCode}");
        var answer = await response.Content.ReadAsByteArrayAsync();

        response.Headers.GetValues("X-Hash").Single().ShouldBe(Convert.ToHexString(SHA256.HashData(body)));
        Convert.ToHexString(SHA256.HashData(answer)).ShouldBe(Convert.ToHexString(SHA256.HashData(Answer(answerSeed, answerLength))));
    }

    private async Task ServeAsync(HttpContext http)
    {
        _served.AddOrUpdate(http.Request.Headers["X-Call"].ToString(), 1, (_, times) => times + 1);
        http.Response.Headers["X-Hash"] = Convert.ToHexString(await SHA256.HashDataAsync(http.Request.Body, http.RequestAborted));
        var asked = http.Request.Headers["X-Answer"].ToString().Split('/').Select(int.Parse).ToList();
        await http.Response.Body.WriteAsync(Answer(asked[0], asked[1]), http.RequestAborted);
        await http.Response.CompleteAsync();
    }

    private static byte[] Answer(int seed, int length)
    {
        var answer = new byte[length];
        new Random(seed).NextBytes(answer);
        return answer;
    }

    // A stream written and read at once. One that is given up on is left with bytes on their way in both
    // directions, and what did come back of it is still what was written, in order.
    private async Task EchoAsync(Random random, bool givesUp)
    {
        var sent = Bytes(random, 3_000_000);
        var until = givesUp ? random.Next(0, sent.Length + 1) : sent.Length;
        var writes = random.Next(1, 100_000);
        using var givenUp = new CancellationTokenSource();
        var stream = await _opening.OpenStreamAsync(EchoTag, CancellationToken.None);
        var writing = Task.Run(async () =>
        {
            try
            {
                for (var offset = 0; offset < sent.Length; offset += writes)
                {
                    await stream.WriteAsync(sent.AsMemory(offset, Math.Min(writes, sent.Length - offset)), givenUp.Token);
                }
            }
            catch (Exception ex) when (givenUp.IsCancellationRequested && ex is IOException or OperationCanceledException)
            {
            }
        });

        var received = new byte[until];
        await stream.ReadExactlyAsync(received);
        received.AsSpan().SequenceEqual(sent.AsSpan(0, until)).ShouldBeTrue("what came back is what was written");
        if (givesUp)
        {
            await givenUp.CancelAsync();
        }

        if (givesUp && random.Next(2) == 0)
        {
            stream.Reset("given up on");
        }

        await stream.DisposeAsync();
        await writing;
    }

    // Mostly small, as most of what a tunnel carries is, and now and then far more than a window.
    private static byte[] Bytes(Random random, int most)
    {
        var bytes = new byte[random.Next(3) == 0 ? random.Next(0, most) : random.Next(0, 5_000)];
        random.NextBytes(bytes);
        return bytes;
    }
}