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

    // A person had the page and it has not been read since: the mark of an earlier reading, which says that
    // asking for it again means loading it, is of the page before they touched it.
    internal bool GivenBack { get; set; }

    // Its page stopped answering, which is what closed the tab: said again to whatever asks for it afterwards,
    // since "closed, browse it again" sends the model straight back to it.
    internal bool Hung { get; set; }

    // Named while the tab is in the person's hands (web_handoff): nothing the agent calls reaches it, and it is
    // not evicted, until they give it back. A window it opens meanwhile is theirs under the same name.
    internal string? Lending { get; set; }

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

    internal const int MaxDialogsKept = 20;
    internal const int MaxDownloadsKept = 8;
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
            // The last ones: a page that alerts on a timer between two calls would fill the next answer.
            if (_dialogs.Count == MaxDialogsKept)
            {
                _dialogs.RemoveAt(0);
            }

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

    private readonly List<Task<PageDownload>> _downloads = [];
    private TaskCompletionSource _downloadNoted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // A file the page is handing over, kept by `keep` (PageFiles.KeepAsync, which never throws). False past
    // what one answer tells of: a page that hands files over in a loop is not kept up with.
    internal bool Note(Func<Task<PageDownload>> keep)
    {
        lock (_dialogGate)
        {
            if (_downloads.Count >= MaxDownloadsKept)
            {
                return false;
            }

            _downloads.Add(keep());
            _downloadNoted.TrySetResult();
            return true;
        }
    }

    // Waits for each file to be kept or given up on: the answer that tells of a file says where it is.
    internal async Task<IReadOnlyList<PageDownload>> TakeDownloadsAsync(TimeSpan expecting = default)
    {
        if (expecting > TimeSpan.Zero)
        {
            Task noted;
            lock (_dialogGate)
            {
                noted = _downloadNoted.Task;
            }

            await Task.WhenAny(noted, Task.Delay(expecting));
        }

        List<Task<PageDownload>> taken;
        lock (_dialogGate)
        {
            taken = [.. _downloads];
            _downloads.Clear();
            if (_downloadNoted.Task.IsCompleted)
            {
                _downloadNoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        return await Task.WhenAll(taken);
    }

    // Taken by BrowserSessionManager.LockTabAsync.
    internal SemaphoreSlim Gate { get; } = new(1, 1);
}