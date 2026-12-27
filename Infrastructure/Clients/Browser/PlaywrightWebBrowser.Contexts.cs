using System.Text.Json.Nodes;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The anonymous context and one per person, and the remembered state a person's context is made from and
// saved back to (browsing-as-person.md).
public partial class PlaywrightWebBrowser
{
    public async Task ClearCookiesAsync()
    {
        foreach (var context in LiveContexts())
        {
            try
            {
                await context.ClearCookiesAsync();
            }
            catch (PlaywrightException)
            {
                // Already closed.
            }
        }
    }

    // Asked inside the reconnect-retried operation, so a retry gets the new connection's context.
    internal async Task<IBrowserContext> ContextForAsync(string? person)
    {
        if (person is null)
        {
            return _anonymous ?? throw ConnectionAway();
        }

        Task<IBrowserContext> made;
        lock (_contexts)
        {
            // A faulted one is made again: an unreadable record refuses every browse as the person.
            if (!_personContexts.TryGetValue(person, out made!) || made.IsFaulted || made.IsCanceled)
            {
                made = NewPersonContextAsync(person, storageState: null);
                _personContexts[person] = made;
            }
        }

        return await made;
    }

    // Another call is replacing the connection: told as the closed connection it is, the caller's own retry waits
    // for the new one.
    private static PlaywrightException ConnectionAway() => new("Connection closed: it is being replaced.");

    // The person's context where one stands: asking for a page of theirs never makes one, or opens their logins.
    private async Task<IBrowserContext?> OpenContextOfAsync(string person)
    {
        Task<IBrowserContext>? made;
        lock (_contexts)
        {
            made = _personContexts.GetValueOrDefault(person);
        }

        return made is { IsCompletedSuccessfully: true } ? await made : null;
    }

    public event Action<string, string>? PersonActivity;

    public event Action? ContextsClosed;

    private async Task<IBrowserContext> NewPersonContextAsync(string person, string? storageState)
    {
        storageState ??= personStates is null ? null : (await personStates.LoadAsync(person))?.StorageState;
        var context = await NewContextAsync(_browser ?? throw ConnectionAway(), storageState);
        context.RequestFinished += (_, request) =>
        {
            try
            {
                PersonActivity?.Invoke(person, request.Url);
            }
            catch
            {
                // A listener's failure must not reach the browser's event loop.
            }
        };
        return context;
    }

    public async Task<string?> ExportStateAsync(string person, CancellationToken ct = default)
    {
        Task<IBrowserContext>? made;
        lock (_contexts)
        {
            made = _personContexts.GetValueOrDefault(person);
        }

        if (made is not { IsCompletedSuccessfully: true })
        {
            return null;
        }

        try
        {
            return await made.Result.StorageStateAsync(new BrowserContextStorageStateOptions { IndexedDB = true });
        }
        catch (PlaywrightException)
        {
            // The context died with its connection; nothing it held is left to save.
            return null;
        }
    }

    // In the storage state's own cookie shape, so one filter and one restore serve both exports.
    public async Task<string?> ExportCookiesAsync(string person, CancellationToken ct = default)
    {
        Task<IBrowserContext>? made;
        lock (_contexts)
        {
            made = _personContexts.GetValueOrDefault(person);
        }

        if (made is not { IsCompletedSuccessfully: true })
        {
            return null;
        }

        try
        {
            var cookies = await made.Result.CookiesAsync();
            return new JsonObject
            {
                ["cookies"] = new JsonArray([.. cookies.Select(StoredCookie)]),
                ["origins"] = new JsonArray()
            }.ToJsonString();
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    private static JsonNode StoredCookie(BrowserContextCookiesResult cookie)
    {
        var stored = new JsonObject
        {
            ["name"] = cookie.Name,
            ["value"] = cookie.Value,
            ["domain"] = cookie.Domain,
            ["path"] = cookie.Path,
            ["expires"] = cookie.Expires,
            ["httpOnly"] = cookie.HttpOnly,
            ["secure"] = cookie.Secure,
            ["sameSite"] = cookie.SameSite.ToString()
        };
        if (cookie.PartitionKey is { } partitionKey)
        {
            stored["partitionKey"] = partitionKey;
        }

        return stored;
    }

    public async Task ReplaceStateAsync(string person, string storageState, CancellationToken ct = default)
    {
        await EnsureInitializedAsync();
        // Made before the swap: one that fails to come up leaves the old in place.
        var made = await NewPersonContextAsync(person, storageState);
        Task<IBrowserContext>? old;
        lock (_contexts)
        {
            old = _personContexts.GetValueOrDefault(person);
            _personContexts[person] = Task.FromResult(made);
        }

        if (old is { IsCompletedSuccessfully: true })
        {
            lock (_contexts)
            {
                _contexts.Remove(old.Result);
            }

            try
            {
                await old.Result.CloseAsync();
            }
            catch (PlaywrightException)
            {
                // Already gone.
            }
        }
    }

    private IReadOnlyList<IBrowserContext> LiveContexts()
    {
        lock (_contexts)
        {
            return [.. _contexts];
        }
    }

    private async Task<IBrowserContext> NewContextAsync(IBrowser browser, string? storageState = null)
    {
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            StorageState = storageState,
            ViewportSize = new ViewportSize { Width = 1920, Height = 1080 },
            // The timezone of the address it browses from: a site comparing the two sees one place.
            Locale = "en-US",
            TimezoneId = timeZone ?? DefaultTimeZone,
            HasTouch = false,
            IsMobile = false,
            JavaScriptEnabled = true,
            ExtraHTTPHeaders = new Dictionary<string, string>
            {
                ["Accept-Language"] = "en-US,en;q=0.9"
            }
        });

        await context.AddInitScriptAsync(MainFrameNavigationWatch.LeavingMark);
        context.SetDefaultTimeout((float?)operationTimeout?.TotalMilliseconds ?? DefaultOperationTimeoutMs);
        lock (_contexts)
        {
            _contexts.Add(context);
        }

        return context;
    }

    // Each on its own, so one already dead does not keep the rest open.
    private async Task CloseContextsAsync()
    {
        IReadOnlyList<IBrowserContext> contexts;
        lock (_contexts)
        {
            contexts = [.. _contexts];
            _contexts.Clear();
            _personContexts.Clear();
        }

        foreach (var context in contexts)
        {
            try
            {
                await context.CloseAsync();
            }
            catch (PlaywrightException)
            {
                // Already gone with its connection.
            }
        }

        try
        {
            ContextsClosed?.Invoke();
        }
        catch
        {
            // A listener's failure must not keep the connection from being replaced.
        }
    }
}