namespace Infrastructure.Clients.Browser;

// The action shape of an intent: an act, then the answer from the popup it opened or from the acting tab.
public partial class BrowserSessionManager
{
    // A non-null `act` result (a refusal) short-circuits; the class constraint lets null mean "carry on".
    public async Task<TabOutcome<T>> OnRefAsync<T>(
        string sessionId,
        string refString,
        StampPolicy stamping,
        Func<TabWorkContext, Task<T?>> act,
        Func<TabWorkContext, Task<T>> answer,
        PopupAnswer<T> popup,
        CancellationToken ct = default) where T : class
    {
        if (RouteToWall<T>(sessionId, refString, out var session, out var tab) is { } wall)
        {
            return wall;
        }

        using var tabLock = await LockTabAsync(tab!, ct);
        if (tab!.Page.IsClosed)
        {
            return new TabOutcome<T>.Closed(tab.RequestedUrl);
        }

        if (ReRouteUnderLock<T>(sessionId, refString) is { } lateWall)
        {
            return lateWall;
        }

        return await ActOnLockedTabAsync(session!, tab, stamping, act, answer, popup, ct);
    }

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

    private async Task<TabOutcome<T>> ActOnLockedTabAsync<T>(
        BrowserSession session,
        BrowserTab tab,
        StampPolicy stamping,
        Func<TabWorkContext, Task<T?>> act,
        Func<TabWorkContext, Task<T>> answer,
        PopupAnswer<T> popup,
        CancellationToken ct) where T : class
    {
        if (tab.Lending is not null)
        {
            return new TabOutcome<T>.WithThePerson(SafeUrl(tab.Page));
        }

        var startedAt = Touch(session, tab);
        var ctx = new TabWorkContext(this, session, tab, stamping, SafeUrl(tab.Page), startedAt, ct);
        try
        {
            T? result;
            try
            {
                // A popup left over from an earlier call on this tab must not divert this answer.
                TakePendingPopup(session.SessionId, tab);

                // Each phase is bounded on its own, so a wedge closes the page that wedged: the
                // acting tab for the act and its answer, the popup for the popup's.
                var acted = await WithinDeadlineAsync(tab, ctx, () => act(ctx), ct);
                if (!acted.Finished)
                {
                    return new TabOutcome<T>.Unresponsive(tab.RequestedUrl);
                }

                result = acted.Result;
                if (result is null)
                {
                    if (TakePendingPopup(session.SessionId, tab) is { } popupTab)
                    {
                        // The popup replaces the acting tab's answer, never its bookkeeping (an act
                        // that moved the tab must still unmake its refs). Committed first, so the
                        // popup's own tail touches last and stays current.
                        CommitTail(session, tab, ctx, supersedeAlways: false);
                        if (await AnswerFromPopupAsync(session, popupTab, popup, ct) is { } popupOutcome)
                        {
                            return popupOutcome;
                        }
                    }

                    var answered = await WithinDeadlineAsync(tab, ctx, () => answer(ctx), ct);
                    if (!answered.Finished)
                    {
                        return new TabOutcome<T>.Unresponsive(tab.RequestedUrl);
                    }

                    result = answered.Result;
                }
            }
            catch (Exception ex) when (IsConnectionClosed(ex) && tab.Page.IsClosed)
            {
                return new TabOutcome<T>.Closed(tab.RequestedUrl);
            }

            if (tab.Page.IsClosed)
            {
                return new TabOutcome<T>.Closed(tab.RequestedUrl);
            }

            CommitTail(session, tab, ctx, supersedeAlways: false);
            return new TabOutcome<T>.Ran(result);
        }
        finally
        {
            ctx.End();
        }
    }

    // Nested inside the acting tab's lock: a popup is always a fresh page, so the nesting cannot cycle. Null
    // hands the answer back to the acting tab (a popup evicted or self-closed is no failure); a popup that
    // stopped answering is the action's answer, since it has already taken current.
    private async Task<TabOutcome<T>?> AnswerFromPopupAsync<T>(
        BrowserSession session, BrowserTab popupTab, PopupAnswer<T> popup, CancellationToken ct)
        where T : class
    {
        using var popupLock = await LockTabAsync(popupTab, ct);
        if (popupTab.Page.IsClosed)
        {
            return null;
        }

        var ctx = new TabWorkContext(
            this, session, popupTab, popup.Stamping, SafeUrl(popupTab.Page), popupTab.LastTouch, ct);
        try
        {
            T result;
            try
            {
                var answered = await WithinDeadlineAsync(popupTab, ctx, () => popup.Answer(ctx), ct);
                if (!answered.Finished)
                {
                    return new TabOutcome<T>.Unresponsive(popupTab.RequestedUrl);
                }

                result = answered.Result;
            }
            catch (Exception ex) when (IsConnectionClosed(ex) && popupTab.Page.IsClosed)
            {
                // An auto-closing OAuth or ad window: its death is not the connection's.
                return null;
            }

            if (popupTab.Page.IsClosed)
            {
                return null;
            }

            CommitTail(session, popupTab, ctx, supersedeAlways: false);
            return new TabOutcome<T>.Ran(result, PopupAnswered: true);
        }
        finally
        {
            ctx.End();
        }
    }
}