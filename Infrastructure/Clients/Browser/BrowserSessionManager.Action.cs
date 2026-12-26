namespace Infrastructure.Clients.Browser;

// The action shape of an intent: an act, then the answer from the popup it opened or from the acting tab.
public partial class BrowserSessionManager
{
    // A non-null `act` result (a refusal) short-circuits; the class constraint lets null mean "carry on".
    public Task<TabOutcome<T>> OnRefAsync<T>(
        string sessionId,
        string refString,
        StampPolicy stamping,
        Func<TabWorkContext, Task<T?>> act,
        Func<TabWorkContext, Task<T>> answer,
        PopupAnswer<T> popup,
        CancellationToken ct = default) where T : class =>
        OnLockedRefTabAsync(
            sessionId, refString,
            (session, tab) => ActOnLockedTabAsync(session, tab, stamping, act, answer, popup, ct), ct);

    // The same action on the tab the last call touched: a gesture on the page itself opens windows as an element does.
    public Task<TabOutcome<T>> OnCurrentTabAsync<T>(
        string sessionId,
        StampPolicy stamping,
        Func<TabWorkContext, Task<T?>> act,
        Func<TabWorkContext, Task<T>> answer,
        PopupAnswer<T> popup,
        CancellationToken ct = default) where T : class =>
        OnLockedCurrentTabAsync(
            sessionId, (session, tab) => ActOnLockedTabAsync(session, tab, stamping, act, answer, popup, ct), ct);

    private Task<TabOutcome<T>> ActOnLockedTabAsync<T>(
        BrowserSession session,
        BrowserTab tab,
        StampPolicy stamping,
        Func<TabWorkContext, Task<T?>> act,
        Func<TabWorkContext, Task<T>> answer,
        PopupAnswer<T> popup,
        CancellationToken ct) where T : class =>
        OnTouchedTabAsync<T>(session, tab, stamping, replaced: null, async ctx =>
        {
            // A popup left over from an earlier call on this tab must not divert this answer.
            TakePendingPopup(session.SessionId, tab);

            var acted = await RunPhaseAsync(tab, ctx, () => act(ctx), ct);
            if (acted is not TabOutcome<T?>.Ran { Result: null })
            {
                return acted!;
            }

            if (TakePendingPopup(session.SessionId, tab) is { } popupTab)
            {
                // The popup replaces the acting tab's answer, never its bookkeeping (an act that moved the tab
                // must still unmake its refs). Committed first, so the popup's own tail touches last and stays
                // current.
                CommitTail(session, tab, ctx);
                if (await AnswerFromPopupAsync(session, popupTab, popup, ct) is { } popupOutcome)
                {
                    return popupOutcome;
                }
            }

            return await RunPhaseAsync(tab, ctx, () => answer(ctx), ct);
        }, ct);

    // Nested inside the acting tab's lock: a popup is always a fresh page, so the nesting cannot cycle. Null
    // hands the answer back to the acting tab: a popup evicted or closed by its site (an auto-closing OAuth or ad
    // window) is no failure. One that stopped answering is the action's answer, since it has already taken current.
    private async Task<TabOutcome<T>?> AnswerFromPopupAsync<T>(
        BrowserSession session, BrowserTab popupTab, PopupAnswer<T> popup, CancellationToken ct)
        where T : class
    {
        using var popupLock = await LockTabAsync(popupTab, ct);
        if (popupTab.Page.IsClosed)
        {
            return null;
        }

        // Its adoption touched it: touched again here, it would take current back from a call since.
        var answered = await CommittedAsync(
            session, popupTab,
            new TabWorkContext(
                this, session, popupTab, popup.Stamping, SafeUrl(popupTab.Page), popupTab.LastTouch,
                replaced: true, ct),
            ctx => RunPhaseAsync(popupTab, ctx, () => popup.Answer(ctx), ct));
        return answered switch
        {
            TabOutcome<T>.Ran ran => ran with { PopupAnswered = true },
            TabOutcome<T>.Closed => null,
            _ => answered
        };
    }
}