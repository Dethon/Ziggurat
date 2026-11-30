using System.Security.Cryptography;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Domain.Security.Signing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Integration.Tunnels;

// How the streams of one tunnel share its one WebSocket. Nothing one of them does, or fails to do, may
// stop another: a tunnel carries a household's calls, its channel and its files side by side. Bodies are
// far larger than every buffer between the two ends put together, so a reader that stops is felt.
public class TunnelFlowTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";
    private const string ServerName = "voice";
    private const string Tag = "chat";
    private const string EchoTag = "echo";
    private const int Large = 64 * 1024 * 1024;

    // Read by its server, so under the most a server takes (30 MB).
    private const int Uploaded = 24 * 1024 * 1024;

    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(15);

    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _lemonade = TestPort.GetAvailable();
    private readonly int _listener = TestPort.GetAvailable();
    private readonly EchoListener _echo = new();
    private string _household = null!;
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
    private TunnelledServer _server = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        _household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
        _relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString,
            SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory }), new RecordingMetricsPublisher(),
            audio: HeldOpenAsync);
        _server = await TunnelledServer.StartAsync(
            _relay.Hub,
            (await _accounts.MintTunnelCredentialAsync(_household, ServerName)).Credential,
            ServerName,
            backCalls: new Dictionary<string, int> { [BackCallProtocol.Lemonade] = _lemonade },
            listeners: new Dictionary<string, int> { [Tag] = _listener },
            elsewhere: new Dictionary<string, int> { [EchoTag] = _echo.Port },
            routes: app =>
            {
                app.MapGet("/who", () => "here");
                app.MapPost("/unread", HeldOpenAsync);
                app.MapGet("/large", (HttpContext http) => WriteAsync(http.Response.Body, Large, http.RequestAborted));
                app.MapPost("/hash", async (HttpRequest request, CancellationToken ct) =>
                    Results.Text(await HashAsync(request.Body, ct)));
                app.MapGet("/seeded/{seed}", (int seed) => Results.Stream(Seeded(seed)));
            });
        _client = new HttpClient(_relay.Registry.StreamsTo(_household, ServerName, Tag))
        {
            BaseAddress = new Uri("http://voice.tunnel"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        await Eventually.Until(
            () => _relay.Registry.Find(_household, ServerName) is not null && _server.IsAdmitted, "the tunnel opens");
    }

    public async Task DisposeAsync()
    {
        _released.TrySetResult();
        _client.Dispose();
        await _server.DisposeAsync();
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        await _echo.DisposeAsync();
        TestPort.Release(_lemonade);
        TestPort.Release(_listener);
        Directory.Delete(_keyDirectory, recursive: true);
    }

    [Fact]
    public async Task AnUploadItsServerNeverReads_HoldsUpNoOtherStream()
    {
        using var upload = new CancellationTokenSource();
        var unread = new UploadedBody(Large);
        var uploading = _client.PostAsync("/unread", unread, upload.Token);
        await unread.Stalled();

        (await _client.GetStringAsync("/who").WaitAsync(_promptly)).ShouldBe("here");

        unread.Sent.ShouldBeLessThan(Large, "the upload nobody reads is what the other request went past");
        await upload.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(uploading.WaitAsync(_promptly));
    }

    [Fact]
    public async Task AnAnswerTheAgentNeverReads_HoldsUpNoOtherStream()
    {
        using var unread = await _client.GetAsync("/large", HttpCompletionOption.ResponseHeadersRead);
        await Eventually.Settle();

        (await _client.GetStringAsync("/who").WaitAsync(_promptly)).ShouldBe("here");
    }

    [Fact]
    public async Task ABackCallNobodyReads_HoldsUpNoOtherStream()
    {
        using var deployment = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_lemonade}"), Timeout = Timeout.InfiniteTimeSpan };
        using var upload = new CancellationTokenSource();
        var unread = new UploadedBody(Large);
        var uploading = deployment.PostAsync("/v1/audio/transcriptions", unread, upload.Token);
        await unread.Stalled();

        (await _client.GetStringAsync("/who").WaitAsync(_promptly)).ShouldBe("here");

        await upload.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(uploading.WaitAsync(_promptly));
    }

    // Both directions carry more than every buffer holds, all of it read slowly, on streams of their own.
    [Fact]
    public async Task LargeBodiesBothWaysAtOnce_ArriveWhole()
    {
        var uploads = Enumerable.Range(0, 3).Select(async _ =>
        {
            var sent = new UploadedBody(Uploaded);
            using var response = await _client.PostAsync("/hash", sent);
            (await response.Content.ReadAsStringAsync()).ShouldBe(await sent.Hash);
        });
        var downloads = Enumerable.Range(0, 3).Select(async seed =>
        {
            await using var body = await _client.GetStreamAsync($"/seeded/{seed}");
            (await HashAsync(body, CancellationToken.None)).ShouldBe(await HashAsync(Seeded(seed), CancellationToken.None));
        });

        await Task.WhenAll(uploads.Concat(downloads)).WaitAsync(TimeSpan.FromMinutes(2));

        (await _client.GetStringAsync("/who").WaitAsync(_promptly)).ShouldBe("here");
    }

    // One stream used both ways at once, as a WebSocket upgraded inside it is: what is written comes
    // straight back, so each direction's window is only ever credited by the other's reading.
    [Fact]
    public async Task OneStreamWrittenAndReadAtOnce_CarriesMoreThanItsWindowBothWays()
    {
        await using var echo = await _relay.Registry.Find(_household, ServerName)!.OpenStreamAsync(EchoTag, CancellationToken.None);
        var sent = RandomNumberGenerator.GetBytes(Uploaded);

        var writing = Task.Run(async () =>
        {
            for (var offset = 0; offset < sent.Length; offset += 100_000)
            {
                await echo.WriteAsync(sent.AsMemory(offset, Math.Min(100_000, sent.Length - offset)));
            }
        });
        var received = new byte[sent.Length];
        await echo.ReadExactlyAsync(received).AsTask().WaitAsync(TimeSpan.FromMinutes(2));
        await writing;

        received.ShouldBe(sent);
    }

    // A stream's bytes cost more than their length, so a great many tiny writes fill a window too, and
    // are credited as large ones are.
    [Fact]
    public async Task ManyTinyWrites_AllArrive()
    {
        await using var echo = await _relay.Registry.Find(_household, ServerName)!.OpenStreamAsync(EchoTag, CancellationToken.None);
        const int writes = 100_000;

        var writing = Task.Run(async () =>
        {
            for (var i = 0; i < writes; i++)
            {
                await echo.WriteAsync(new[] { (byte)i });
            }
        });
        var received = new byte[writes];
        await echo.ReadExactlyAsync(received).AsTask().WaitAsync(TimeSpan.FromMinutes(2));
        await writing;

        received.ShouldBe(Enumerable.Range(0, writes).Select(i => (byte)i));
    }

    private static Stream Seeded(int seed)
    {
        var bytes = new byte[Uploaded];
        new Random(seed).NextBytes(bytes);
        return new MemoryStream(bytes);
    }

    private static async Task<string> HashAsync(Stream body, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[4 * 1024];
        while (await body.ReadAsync(buffer, ct) is > 0 and var read)
        {
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private Task HeldOpenAsync(HttpContext http) => _released.Task.WaitAsync(http.RequestAborted);

    private static async Task WriteAsync(Stream to, long bytes, CancellationToken ct)
    {
        var chunk = new byte[64 * 1024];
        for (var left = bytes; left > 0; left -= chunk.Length)
        {
            await to.WriteAsync(chunk, ct);
        }
    }

    // A body of random bytes that says how much of it has been taken, and what it hashed to.
    private sealed class UploadedBody(long length) : HttpContent
    {
        private readonly TaskCompletionSource<string> _hash = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _sent;

        public long Sent => Interlocked.Read(ref _sent);

        public Task<string> Hash => _hash.Task;

        // Once some of it has gone and no more goes: every buffer on the way is full.
        public async Task Stalled()
        {
            await Eventually.Until(
                async () =>
                {
                    var before = Sent;
                    await Task.Delay(250);
                    return before > 0 && before == Sent;
                },
                "the upload fills every buffer on its way");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var chunk = new byte[64 * 1024];
            for (var left = length; left > 0; left -= chunk.Length)
            {
                Random.Shared.NextBytes(chunk);
                hash.AppendData(chunk);
                await stream.WriteAsync(chunk);
                Interlocked.Add(ref _sent, chunk.Length);
            }

            _hash.TrySetResult(Convert.ToHexString(hash.GetHashAndReset()));
        }

        protected override bool TryComputeLength(out long computed)
        {
            computed = length;
            return true;
        }
    }
}