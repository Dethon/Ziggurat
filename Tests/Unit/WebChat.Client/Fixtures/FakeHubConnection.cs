using Microsoft.AspNetCore.SignalR.Client;
using WebChat.Client.Contracts;

namespace Tests.Unit.WebChat.Client.Fixtures;

public sealed record HubCall(string MethodName, object?[] Arguments);

public sealed class FakeHubConnection : IChatHubConnection
{
    private readonly Dictionary<string, List<Delegate>> _handlers = [];
    private readonly Dictionary<string, Func<object?[], object?>> _answers = [];
    private readonly List<HubCall> _calls = [];

    // A copy: the client calls from its own continuations while a test reads, and a list read as it
    // grew threw under a busy suite ("Collection was modified").
    public IReadOnlyList<HubCall> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    public void Answer(string methodName, object? answer) => _answers[methodName] = _ => answer;

    public void Answer(string methodName, Func<object?[], object?> answer) => _answers[methodName] = answer;

    // As scripted so far, for a test that puts something in front of it.
    public Func<object?[], object?> AnswerTo(string methodName) => _answers[methodName];

    public HubConnectionState State { get; set; } = HubConnectionState.Disconnected;
    public Func<CancellationToken, Task> StartBehavior { get; set; } = _ => Task.CompletedTask;
    public Func<CancellationToken, Task<bool>> PingBehavior { get; set; } = _ => Task.FromResult(true);
    public bool Disposed { get; private set; }

    // The transport drops as the start ends, before whoever started it has heard so.
    public bool LostAsItStarts { get; init; }

    public IReadOnlyCollection<string> BoundWireNames => _handlers
        .Where(pair => pair.Value.Count > 0)
        .Select(pair => pair.Key)
        .ToList();

    public event Func<Exception?, Task>? Closed;
    public event Func<Exception?, Task>? Reconnecting;
    public event Func<string?, Task>? Reconnected;

    public IDisposable On<T>(string methodName, Action<T> handler)
    {
        var registered = _handlers.TryGetValue(methodName, out var existing)
            ? existing
            : _handlers[methodName] = [];

        registered.Add(handler);
        return new Registration(registered, handler);
    }

    public void Raise<T>(string methodName, T payload)
    {
        if (!_handlers.TryGetValue(methodName, out var registered))
        {
            return;
        }

        registered.OfType<Action<T>>().ToList().ForEach(handler => handler(payload));
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        State = HubConnectionState.Connecting;
        try
        {
            await StartBehavior(cancellationToken);
        }
        catch
        {
            State = HubConnectionState.Disconnected;
            throw;
        }

        State = LostAsItStarts ? HubConnectionState.Disconnected : HubConnectionState.Connected;
    }

    public Task<bool> PingAsync(CancellationToken cancellationToken) => PingBehavior(cancellationToken);

    // An answer scripted as a task is one still on its way: the call waits for it, as it would on the wire.
    public async Task<HubResult<T>> InvokeAsync<T>(string methodName, params object?[] args)
    {
        Record(methodName, args);
        var answer = _answers.TryGetValue(methodName, out var scripted) ? scripted(args) : default(T);
        return HubResult<T>.Answered(answer is Task<T?> onItsWay ? await onItsWay : (T?)answer);
    }

    public Task<HubResult<Nothing>> InvokeAsync(string methodName, params object?[] args)
    {
        Record(methodName, args);
        _answers.TryGetValue(methodName, out var scripted);
        scripted?.Invoke(args);
        return Task.FromResult(HubResult<Nothing>.Answered(default));
    }

    // Opened through the same helper the real hub connection uses, so a scripted stream that
    // dies on its first pull answers here exactly when it would answer on the wire.
    public async Task<HubResult<IAsyncEnumerable<T>>> StreamAsync<T>(string methodName, params object?[] args)
    {
        Record(methodName, args);
        var stream = (_answers.TryGetValue(methodName, out var scripted) ? scripted(args) : null) switch
        {
            null => EmptyStream<T>(),
            IAsyncEnumerable<T> items => items,
            Task<T> onItsWay => StreamOf(onItsWay),
            var one => StreamOf(Task.FromResult((T)one))
        };
        return HubResult<IAsyncEnumerable<T>>.Answered(await HubStream.OpenAsync(stream));
    }

    private static async IAsyncEnumerable<T> StreamOf<T>(Task<T> one)
    {
        yield return await one;
    }

    private void Record(string methodName, object?[] args)
    {
        lock (_calls)
        {
            _calls.Add(new HubCall(methodName, args));
        }
    }

    private static async IAsyncEnumerable<T> EmptyStream<T>()
    {
        await Task.CompletedTask;
        yield break;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        State = HubConnectionState.Disconnected;
        return ValueTask.CompletedTask;
    }

    public Task RaiseClosedAsync(Exception? exception) => Closed?.Invoke(exception) ?? Task.CompletedTask;

    public Task RaiseReconnectingAsync(Exception? exception) => Reconnecting?.Invoke(exception) ?? Task.CompletedTask;

    public Task RaiseReconnectedAsync(string? connectionId) => Reconnected?.Invoke(connectionId) ?? Task.CompletedTask;

    private sealed class Registration(List<Delegate> registered, Delegate handler) : IDisposable
    {
        public void Dispose() => registered.Remove(handler);
    }
}