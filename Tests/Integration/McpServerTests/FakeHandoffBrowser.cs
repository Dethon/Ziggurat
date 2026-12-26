using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Infrastructure.Clients.Browser;

namespace Tests.Integration.McpServerTests;

// Handoff tabs with no browser behind them: which were opened, for whom, at what url, and which
// are still open. A test closes one itself to stage the browser restarting under it.
internal sealed class FakeHandoffBrowser : IHandoffBrowser, IPersonContexts
{
    // What the person's context would export now; null is no context on this connection.
    public string? State { get; set; }

    // Thrown by the next open, as the browser does for a person whose saved logins will not open.
    public Exception? OpenFails { get; set; }

    public event Action<string, string>? PersonActivity;

#pragma warning disable CS0067 // Nothing here restarts.
    public event Action? ContextsClosed;
#pragma warning restore CS0067

    public void RaiseActivity(string person, string url) => PersonActivity?.Invoke(person, url);

    public Task<string?> ExportStateAsync(string person, CancellationToken ct = default) => Task.FromResult(State);

    public Task<string?> ExportCookiesAsync(string person, CancellationToken ct = default) =>
        Task.FromResult(State is null
            ? null
            : new JsonObject
            {
                ["cookies"] = JsonNode.Parse(State)!["cookies"]?.DeepClone() ?? new JsonArray(),
                ["origins"] = new JsonArray()
            }.ToJsonString());

    public Task ReplaceStateAsync(string person, string storageState, CancellationToken ct = default)
    {
        State = storageState;
        return Task.CompletedTask;
    }

    public sealed record Opened(string Id, string Person, string Url, (string Session, bool AsPerson)? Lent = null);

    private readonly ConcurrentDictionary<string, Opened> _open = new();
    private readonly ConcurrentQueue<Opened> _opened = new();

    public IReadOnlyList<Opened> OpenedTabs => [.. _opened];

    public ConcurrentQueue<HandoffInput> Inputs { get; } = new();

    public IReadOnlyList<string> Hosts { get; set; } = [];

    public Task<string> OpenHandoffAsync(string person, string url, CancellationToken ct = default)
    {
        if (OpenFails is { } fails)
        {
            throw fails;
        }

        // Opening a tab loads its page, and the page's requests finish in the person's context
        // before the open returns.
        PersonActivity?.Invoke(person, url);
        var opened = new Opened(Guid.NewGuid().ToString("N"), person, url);
        _open[opened.Id] = opened;
        _opened.Enqueue(opened);
        return Task.FromResult(opened.Id);
    }

    public bool IsHandoffOpen(string handoffId) => _open.ContainsKey(handoffId);

    // The pages the browse sessions have open, by session and address; true is one open as the person.
    public ConcurrentDictionary<(string Session, string Url), bool> SessionPages { get; } = new();

    // Each page given back, and whether the person had finished with it.
    public ConcurrentQueue<(string Id, bool Finished)> GivenBack { get; } = new();

    public Task<HandedPage?> HandOverPageAsync(string sessionId, string person, string url, CancellationToken ct = default)
    {
        if (!SessionPages.TryGetValue((sessionId, url), out var asPerson))
        {
            return Task.FromResult<HandedPage?>(null);
        }

        SessionPages.TryRemove((sessionId, url), out _);
        var page = new Opened(Guid.NewGuid().ToString("N"), person, url, (sessionId, asPerson));
        _open[page.Id] = page;
        return Task.FromResult<HandedPage?>(new HandedPage(page.Id, asPerson));
    }

    // The person follows a link on the page they were handed.
    public void PersonGoesTo(string url)
    {
        var handed = _open.Values.Single(open => open.Lent is not null);
        _open[handed.Id] = handed with { Url = url };
    }

    public IReadOnlyList<string> HandoffUrls(string handoffId) =>
        _open.GetValueOrDefault(handoffId) is { } open ? [open.Url] : [];

    public Task CloseHandoffAsync(string handoffId, bool finished = false)
    {
        GivenBack.Enqueue((handoffId, finished));
        if (_open.TryRemove(handoffId, out var closed) && closed.Lent is { } lent)
        {
            SessionPages[(lent.Session, closed.Url)] = lent.AsPerson;
        }

        return Task.CompletedTask;
    }

    // The picture the next view is sent: a real JPEG where a browser draws it, else three bytes.
    public byte[] Frame { get; set; } = [0xFF, 0xD8, 0xFF];

    // Where the page's text fields are, as the next view is told.
    public IReadOnlyList<HandoffField>? Fields { get; set; }

    public async Task<IAsyncDisposable> StreamHandoffAsync(
        string handoffId, Func<HandoffFrame, Task> onFrame, Func<IReadOnlyList<HandoffField>, Task>? onFields = null,
        CancellationToken ct = default)
    {
        await onFrame(new HandoffFrame(Frame, 1920, 1080));
        if (Fields is { } fields && onFields is not null)
        {
            await onFields(fields);
        }

        return new Nothing();
    }

    public Task SendHandoffInputAsync(string handoffId, HandoffInput input, CancellationToken ct = default)
    {
        Inputs.Enqueue(input);
        return Task.CompletedTask;
    }

    public IReadOnlyList<string> HandoffVisitedHosts(string handoffId) => Hosts;

    private sealed class Nothing : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}