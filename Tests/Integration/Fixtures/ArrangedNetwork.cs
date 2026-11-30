using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using McpServerApps.Egress;

namespace Tests.Integration.Fixtures;

// Names answer what the test says, in order (the last answer repeats); every dial is recorded and reaches
// a local echo, or the server a test put there (Reaches), whatever address was dialled.
public sealed class ArrangedNetwork : IEgressNetwork, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<IPAddress[]>> _answers = new();
    private readonly ConcurrentDictionary<string, int> _asked = new();
    private readonly ConcurrentQueue<IPEndPoint> _dialled = new();
    private readonly TcpListener _echo = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    public ArrangedNetwork()
    {
        _echo.Start();
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _echo.AcceptTcpClientAsync(_stop.Token);
                _ = client.GetStream().CopyToAsync(client.GetStream(), _stop.Token).ContinueWith(_ => client.Dispose(), TaskScheduler.Default);
            }
        });
    }

    public IPEndPoint? Reaches { get; set; }

    public IReadOnlyList<IPEndPoint> Dialled => [.. _dialled];

    public int Asked(string host) => _asked.GetValueOrDefault(host);

    public void Answer(string host, params IPAddress[] addresses) =>
        _answers.GetOrAdd(host, _ => new ConcurrentQueue<IPAddress[]>()).Enqueue(addresses);

    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        _asked.AddOrUpdate(host, 1, (_, n) => n + 1);
        var queue = _answers.GetValueOrDefault(host);
        IReadOnlyList<IPAddress> answer = queue is null ? []
            : queue.Count > 1 && queue.TryDequeue(out var next) ? next
            : queue.TryPeek(out var last) ? last : [];
        return Task.FromResult(answer);
    }

    public async Task<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        _dialled.Enqueue(endpoint);
        var client = new TcpClient();
        await client.ConnectAsync(Reaches ?? (IPEndPoint)_echo.LocalEndpoint, ct);
        return client.GetStream();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _echo.Stop();
        _stop.Dispose();
    }
}