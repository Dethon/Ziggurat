using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// One live page in a session's pool, addressed only through the refs it stamped or by being current.
internal class BrowserTab(IPage page, string requestedUrl, IBrowserContext context)
{
    public IPage Page { get; } = page;

    // For life: whose cookies its requests carry. Reuse matches only within it; a popup joins its opener's.
    public IBrowserContext Context { get; } = context;

    // Verbatim: the address the model knows to ask for again.
    public string RequestedUrl { get; internal set; } = requestedUrl;

    public string FinalUrl { get; internal set; } = requestedUrl;

    // An action has acted here since a browse last loaded the tab: only then may what stands on it be a page
    // nobody has read. A browse that failed before reading leaves no such page, and its retry must load.
    internal bool LeftByAction { get; set; }

    public long LastTouch { get; internal set; }

    // For a page the site opened, its place in the touch order when it was adopted.
    public long? AdoptedAt { get; internal set; }

    private readonly Lock _popupGate = new();
    private TaskCompletionSource _popupOffered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The popup this tab's last click spawned, waiting for that click's action to answer from it.
    private BrowserTab? _pendingPopup;

    // Completes on a popup offered after the last take, so a wait never mistakes an earlier call's leftover.
    internal Task PopupOffered
    {
        get
        {
            lock (_popupGate)
            {
                return _popupOffered.Task;
            }
        }
    }

    internal void OfferPopup(BrowserTab popup)
    {
        lock (_popupGate)
        {
            _pendingPopup = popup;
            _popupOffered.TrySetResult();
        }
    }

    internal BrowserTab? TakePopup()
    {
        lock (_popupGate)
        {
            var pending = _pendingPopup;
            _pendingPopup = null;
            if (_popupOffered.Task.IsCompleted)
            {
                _popupOffered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return pending;
        }
    }

    // Taken by BrowserSessionManager.LockTabAsync.
    internal SemaphoreSlim Gate { get; } = new(1, 1);
}