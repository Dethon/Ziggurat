using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The one run a gesture has, on a ref, at a point or on the page: aimed, the page before it pictured, listened to and
// marked, done, waited out, and answered from the window it opened or the tab it was done on.
public partial class PlaywrightWebBrowser
{
    // For the answers a gesture's own requests are waiting on, past the watch on what is around it.
    private static readonly TimeSpan _gestureRequestGrace = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan _blankWindowGrace = TimeSpan.FromMilliseconds(1500);

    // What a gesture is aimed at, by what only that knows. Frame is the document it is done in, whose words the
    // answer compares; DoAsync does it, or refuses.
    private sealed record Aim(BoundedFrame Frame, Func<Task<WebActionResult?>> DoAsync)
    {
        // What is drawn around it. Null for the page itself, which is around everything.
        public Func<Task<string>>? AroundAsync { get; init; }

        // Why its element is none the gesture is done to, or null where it is one.
        public Func<Task<WebActionResult?>>? WhyUnfitAsync { get; init; }

        // What stopped a gesture that ran out of time.
        public Func<Task<WebActionResult>>? WhyBlockedAsync { get; init; }

        // What the answer says of it beside what it changed, asked once the answer has numbered the page.
        public Func<Task<string?>>? NoteAsync { get; init; }
    }

    private sealed record Gestured(Aim Aim, PageReading Before, Landing Landing);

    private async Task<TabOutcome<WebActionResult>> ExecuteGestureAsync(WebActionRequest request, CancellationToken ct)
    {
        Gestured? done = null;
        var stamping = StampPolicy.AugmentUnlessNavigated(RefNamespace.Element);
        var popup = new PopupAnswer<WebActionResult>(
            StampPolicy.Restamp(RefNamespace.Element),
            async ctx => await NotedAsync(done!.Aim, await AnswerFromPopupAsync(request.SessionId, ctx, ct)));

        return IsOnRef(request)
            ? await _sessions.OnRefAsync(request.SessionId, request.Ref!, stamping, actAsync, answerAsync, popup, ct)
            : await _sessions.OnCurrentTabAsync(request.SessionId, stamping, actAsync, answerAsync, popup, ct);

        async Task<WebActionResult?> actAsync(TabWorkContext ctx)
        {
            (done, var refusal) = await TryGestureAsync(request, ctx, ct);
            return refusal is { Status: WebActionStatus.ElementNotFound } gone
                // A page on its way somewhere else has nothing to list, and the refusal stands on its own.
                ? await WithWhatIsNewAsync(gone, ctx).IfBetweenDocumentsAsync(gone)
                : refusal;
        }

        async Task<WebActionResult> answerAsync(TabWorkContext ctx) => await NotedAsync(
            done!.Aim, await AnswerFromActedTabAsync(request, ctx, done));
    }

    private static bool IsOnRef(WebActionRequest request) => !string.IsNullOrEmpty(request.Ref);

    private static async Task<WebActionResult> NotedAsync(Aim aim, WebActionResult answer) =>
        aim.NoteAsync is { } noteAsync && await noteAsync() is { } note
            ? answer with { Note = answer.Note is null ? note : $"{note} {answer.Note}" }
            : answer;

    // Exactly one of the two: what was done and came of it, or the refusal that nothing was.
    private async Task<(Gestured? Done, WebActionResult? Refusal)> TryGestureAsync(
        WebActionRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        try
        {
            return await GestureAsync(request, ctx, ct);
        }
        catch (PlaywrightException ex) when (!IsConnectionClosed(ex))
        {
            return (null, Failed(request, ctx.Page.Url, ex));
        }
    }

    private async Task<(Gestured? Done, WebActionResult? Refusal)> GestureAsync(
        WebActionRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        var (aimed, missed) = await AimAsync(request, ctx, ct);
        if (aimed is not { } aim)
        {
            return (null, missed);
        }

        var before = await PageBeforeAsync(ctx.Page, aim.Frame);
        var around = request.Action is WebActionType.Click or WebActionType.Hold && aim.AroundAsync is { } aroundAsync
            ? await aroundAsync()
            : null;

        using var watch = new GestureWatch(ctx.Page.Playwright, ctx.Context);
        using var arrival = await PageArrival.FromKnownPageAsync(ctx, _gestureNavigationDeadline);

        if (request.AcceptDialog)
        {
            // On the page itself the value is the key, the way or the words, and answers nothing.
            ctx.AcceptDialogs(IsOnRef(request) || IsAtAPoint(request) ? request.Value : null);
        }

        // Before the gesture: one that navigated and then timed out still left a page nobody has read.
        ctx.LeftByAction = true;
        try
        {
            if (await aim.DoAsync() is { } refusal)
            {
                return (null, refusal);
            }
        }
        catch (TimeoutException) when (arrival.IsUnderWay)
        {
            // The gesture landed: it is the page it asked for that has not answered, which the settle
            // waits out. Told as a blocked element, the next move was a forced click.
        }
        catch (TimeoutException) when (aim.WhyBlockedAsync is not null)
        {
            return (null, await aim.WhyBlockedAsync());
        }
        catch (PlaywrightException ex) when (!IsConnectionClosed(ex) && aim.WhyUnfitAsync is not null)
        {
            return (null, await aim.WhyUnfitAsync() ?? Failed(request, ctx.Page.Url, ex));
        }

        return (new Gestured(aim, before, await SettleAfterAsync(request.Action, aim, around, ctx, arrival, watch, ct)), null);
    }

    private async Task<(Aim? Aim, WebActionResult? Refusal)> AimAsync(
        WebActionRequest request, TabWorkContext ctx, CancellationToken ct) => request switch
        {
            _ when IsOnRef(request) => await AimAtRefAsync(request, ctx),
            _ when IsAtAPoint(request) => await AimAtPointAsync(request, ctx.Page),
            { Action: WebActionType.Press or WebActionType.Scroll or WebActionType.Wait } =>
                (AimAtThePage(request, ctx, ct), null),
            _ => (null, new WebActionResult(request.SessionId, WebActionStatus.InvalidRequest,
                ctx.Page.Url, false, null, $"ref is required for {request.Action} action."))
        };

    // What the gesture set going is waited out: the page around it, the requests its script made, the navigation
    // either started, and the document that follows. A late load event is not (a posted and redirected form's
    // answer once waited 30 s on one).
    private async Task<Landing> SettleAfterAsync(
        WebActionType action, Aim aim, string? aroundBefore, TabWorkContext ctx, PageArrival arrival, GestureWatch watch,
        CancellationToken ct)
    {
        await QuietAroundAsync(action, aim, ct);
        var asked = await FollowWhatItAskedAsync(ctx, arrival, watch, ct);

        // A click that opened a popup looks, from its own page, like one that did nothing, and so does one
        // whose request the browser has not told of yet: a site's first came over a second late.
        if (IsStillThere(arrival) && aroundBefore is not null && await aim.AroundAsync!() == aroundBefore)
        {
            await ctx.WaitForPopupAsync(_gestureGrace, asked ? watch.WindowAsked : Task.WhenAny(watch.Asked, watch.WindowAsked));
            if (!asked)
            {
                await FollowWhatItAskedAsync(ctx, arrival, watch, ct);
            }
        }

        if (IsStillThere(arrival) && await IsWindowStalledAsync(ctx, watch))
        {
            arrival.GiveUp();
        }

        return await arrival.SettleAsync(ct);
    }

    private static bool IsStillThere(PageArrival arrival) =>
        arrival.Landing is { NewDocument: false, AddressMoved: false };

    // The answers to what the gesture's page has asked, and where it goes with them. False where it has asked
    // nothing yet.
    private async Task<bool> FollowWhatItAskedAsync(
        TabWorkContext ctx, PageArrival arrival, GestureWatch watch, CancellationToken ct)
    {
        var asked = await watch.RequestsAnsweredAsync(_gestureRequestGrace, _sessions.Time, ct);
        await arrival.FollowAsync(ct);
        if (asked && IsStillThere(arrival))
        {
            // The answer just arrived, and what the page's script does with it comes after: what it draws is
            // read once drawn, and where it then goes is followed.
            await PageSettling.StillAsync(ctx.Page, ct);
            await arrival.FollowAsync(ct);
        }

        return asked;
    }

    // The wait for a window the gesture asked for is the wait for its first page: the browser offers it only then.
    // True where that never answered.
    private async Task<bool> IsWindowStalledAsync(TabWorkContext ctx, GestureWatch watch)
    {
        if (watch.WindowDropped is not { } dropped || await ctx.WaitForPopupAsync(_gestureNavigationDeadline, dropped))
        {
            return false;
        }

        if (!dropped.IsCompleted)
        {
            return true;
        }

        // A window whose address was refused is offered blank, just after.
        await ctx.WaitForPopupAsync(_blankWindowGrace);
        return false;
    }

    private const int AroundIntervalMs = 200;
    private const int ShortWaitMs = 300;

    // Until what is around it stops changing. What changes nothing around it by design is given a moment.
    private static async Task QuietAroundAsync(WebActionType action, Aim aim, CancellationToken ct)
    {
        var limitMs = action switch
        {
            WebActionType.Type or WebActionType.Click or WebActionType.Hold or WebActionType.Focus => 2000,
            WebActionType.Hover => 1000,
            _ => 0
        };
        if (limitMs == 0 || aim.AroundAsync is not { } aroundAsync)
        {
            await Task.Delay(ShortWaitMs, ct);
            return;
        }

        var previous = await aroundAsync();
        for (var waitedMs = 0; waitedMs < limitMs; waitedMs += AroundIntervalMs)
        {
            await Task.Delay(AroundIntervalMs, ct);
            var current = await aroundAsync();
            if (current == previous)
            {
                break;
            }

            previous = current;
        }
    }
}