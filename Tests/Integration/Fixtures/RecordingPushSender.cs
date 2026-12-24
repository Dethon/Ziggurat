using System.Net;
using System.Text.Json.Nodes;
using Infrastructure.Clients.Push;

namespace Tests.Integration.Fixtures;

// A push service that keeps what it was handed, as plain JSON before it would be encrypted, and
// answers 410 for the endpoints a test says are gone.
public sealed class RecordingPushSender : IPushMessageSender
{
    private readonly Lock _lock = new();
    private readonly List<(string Endpoint, JsonNode Payload)> _sent = [];

    public HashSet<string> Gone { get; } = [];

    // The endpoints whose push service takes the connection and never answers, and how many sends are at one.
    public HashSet<string> Hanging { get; } = [];

    public int Held => Volatile.Read(ref _held);

    // As each is held, its time already running.
    public Action? WhenHeld { get; set; }

    private int _held;

    // What sending to an endpoint throws, when a test says it fails.
    public Func<string, Exception?>? Fails { get; set; }

    public IReadOnlyList<(string Endpoint, JsonNode Payload)> Sent
    {
        get
        {
            lock (_lock)
            {
                return [.. _sent];
            }
        }
    }

    public async Task SendAsync(string endpoint, string p256dh, string auth, string payload, TimeSpan? heldFor = null,
        CancellationToken ct = default)
    {
        if (Gone.Contains(endpoint))
        {
            throw new WebPushSendException("Gone", HttpStatusCode.Gone);
        }

        if (Fails?.Invoke(endpoint) is { } failure)
        {
            throw failure;
        }

        if (Hanging.Contains(endpoint))
        {
            Interlocked.Increment(ref _held);
            WhenHeld?.Invoke();
            await Task.Delay(Timeout.Infinite, ct);
        }

        lock (_lock)
        {
            _sent.Add((endpoint, JsonNode.Parse(payload)!));
        }
    }
}