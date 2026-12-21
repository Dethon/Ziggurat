using Domain.Contracts;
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

    // Guards what the page raised on its own between calls: its dialogs and its downloads.
    private readonly Lock _dialogGate = new();
    private readonly List<PageDialog> _dialogs = [];
    private bool _acceptDialogs;
    private string? _promptText;

    // The work holding the tab says yes to what its gesture makes the page ask; it lasts that work.
    internal void AcceptDialogs(string? promptText)
    {
        lock (_dialogGate)
        {
            _acceptDialogs = true;
            _promptText = promptText;
        }
    }

    internal void StopAcceptingDialogs()
    {
        lock (_dialogGate)
        {
            _acceptDialogs = false;
            _promptText = null;
        }
    }

    // Answered at once: Playwright holds the page until a dialog is. A question (confirm, prompt) is a yes
    // only when the work said so, since nobody has read it yet; an alert has one answer, and leaving is what
    // the navigation behind a beforeunload meant.
    internal async Task AnswerAsync(IDialog dialog)
    {
        bool accept;
        string? promptText;
        lock (_dialogGate)
        {
            accept = dialog.Type is not (DialogType.Confirm or DialogType.Prompt) || _acceptDialogs;
            promptText = dialog.Type == DialogType.Prompt ? _promptText : null;
            _dialogs.Add(new PageDialog(dialog.Type, dialog.Message, accept));
        }

        try
        {
            await (accept ? dialog.AcceptAsync(promptText) : dialog.DismissAsync());
        }
        catch (PlaywrightException)
        {
            // The page went with its dialog.
        }
    }

    internal IReadOnlyList<PageDialog> TakeDialogs()
    {
        lock (_dialogGate)
        {
            IReadOnlyList<PageDialog> taken = [.. _dialogs];
            _dialogs.Clear();
            return taken;
        }
    }

    private readonly List<PageDownload> _downloads = [];

    // Told, then stopped: a file the page hands over would otherwise fill the browser's disk until its
    // context closed, where nothing can read it.
    internal async Task NoteAsync(IDownload download)
    {
        lock (_dialogGate)
        {
            _downloads.Add(new PageDownload(download.SuggestedFilename, download.Url));
        }

        try
        {
            await download.CancelAsync();
        }
        catch (PlaywrightException)
        {
            // Already over, or gone with its page.
        }
    }

    internal IReadOnlyList<PageDownload> TakeDownloads()
    {
        lock (_dialogGate)
        {
            IReadOnlyList<PageDownload> taken = [.. _downloads];
            _downloads.Clear();
            return taken;
        }
    }

    // Taken by BrowserSessionManager.LockTabAsync.
    internal SemaphoreSlim Gate { get; } = new(1, 1);
}