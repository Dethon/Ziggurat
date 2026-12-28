using System.Diagnostics;
using System.Text.Json;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Xunit.Abstractions;

namespace Tests.E2E.WebChat;

// Pins "one tap selects a conversation" against the gesture that broke it: a flick.
//
// The discriminator the reporter confirmed on the device: the drawer only eats a tap when the
// sheet is *flicked* open to Full in one fast swipe. Opening to Half, or sliding slowly to Full,
// works. So the two tests here differ in exactly one variable — the velocity of the drag that
// opens the sheet — and end in the same place (Full detent), with the same tap on the same row.
//
// Playwright has no touch-drag API, so both gestures are dispatched over CDP
// (Input.dispatchTouchEvent): real, trusted touch input through Chromium's own gesture
// recogniser. Every previous "gesture" test in this suite built its drag from
// `new PointerEvent(...)` inside the page — untrusted events that call the app's handlers but
// never enter the input pipeline, so they can neither produce a fling nor a compatibility click.
// That is why four fixes went green while the phone kept failing.
[Collection(WebChatE2ECollections.Flick)]
[Trait("Category", "E2E")]
public sealed class HearthFlickE2ETests(WebChatE2EFixture fixture, ITestOutputHelper output)
{
    private const double FlickThreshold = -0.6;     // hearth-sheet.js _settle: `if (h._vy < -FLICK) detent = 'Full'`

    // Velocity is pixels-per-frame over the frame interval the drag stamps on its own events.
    // The flick is 37.5px per 16ms frame ≈ -2.3 px/ms, straight into _settle's velocity branch.
    // The slide is 40px per 136ms frame ≈ -0.3 px/ms, which misses that branch — so it has to travel
    // far enough (712px of peek offset down past 0.28 × 776px) for the position-ratio branch to
    // commit Full instead. Same destination, no fling. In few long steps: the phone's whole screen is
    // drawn again for each, a quarter of a second of the machine, and fifty-six of 10px took fifteen.
    private static readonly (double Travel, int Steps, int GapMs, double FrameMs) _flick = (300, 8, 0, 16);
    private static readonly (double Travel, int Steps, int GapMs, double FrameMs) _slide = (560, 14, 18, 136);

    // The control is the slow slide on the same sheet: same start (Peek), same end (Full), same tap,
    // only slower. The reporter says that one works; if it fails too, the flick is measuring something
    // other than the bug.
    [SkippableFact]
    public async Task MobileViewport_FlickingTheSheetOpenThenTappingARow_SelectsThatRow_AsSlidingItOpenSlowlyDoes_AndTheOpenSheetsListStillScrolls()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var sheet = await OpenSheetAsync();

        var flick = await GestureThenTapAsync(sheet, fast: true);

        // The gesture must genuinely be a flick by the app's own measure, or this test has
        // measured nothing at all.
        flick.Vy.ShouldBeLessThan(FlickThreshold, flick.Report);
        flick.DetentAfterGesture.Contains("detent-full").ShouldBeTrue(flick.Report);
        flick.SelectedAfterTap.ShouldBe(flick.AimedRow, flick.Report);

        var slide = await GestureThenTapAsync(sheet, fast: false);

        // Deliberately NOT a flick: the position-ratio branch of _settle commits Full instead.
        slide.Vy.ShouldBeGreaterThan(FlickThreshold, slide.Report);
        slide.DetentAfterGesture.Contains("detent-full").ShouldBeTrue(slide.Report);
        slide.SelectedAfterTap.ShouldBe(slide.AimedRow, slide.Report);

        await TheOpenSheetsListStillScrollsAsync(sheet);
    }

    // The cure for the flick is a non-passive `touchmove` listener on the whole sheet, so the one
    // thing it could plausibly break is the conversation list's own scrolling. `_onDown` bails for
    // targets inside `.hearth-rows` without setting `_dragging`, which is the gate that keeps the
    // list native; this proves that gate end to end rather than by reading it. On the page the taps
    // above were made on: a page of its own was a boot and three more topics for one drag.
    private static async Task TheOpenSheetsListStillScrollsAsync(Sheet sheet)
    {
        var (page, cdp, _, _) = sheet;
        await EnsurePeekAsync(page);
        await page.WaitForFunctionAsync(
            "() => { const h = document.querySelector('.hearth'); return h.classList.contains('detent-peek') && h.getAnimations().length === 0; }",
            null, new PageWaitForFunctionOptions { Timeout = 15_000, PollingInterval = 50 });
        await WebChatE2ETests.DismissApprovalOverlayAsync(page);
        await Assertions.Expect(page.Locator(".approval-modal-overlay"))
            .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 15_000 });
        var handle = await CentreOfAsync(page, ".hearth-handle");
        await DragAsync(cdp, handle.X, handle.Y, handle.Y - _slide.Travel, _slide.Steps, _slide.GapMs, _slide.FrameMs);
        await WaitForSheetSettledAsync(page);

        // A handful of seeded rows need not overflow a full-height sheet, and a list that cannot
        // scroll would pass this test for the wrong reason. Shrink the scroller so the rows it
        // already holds overflow it.
        await page.EvaluateAsync("() => document.querySelector('.hearth-rows').style.maxHeight = '120px'");
        var overflows = await page.EvaluateAsync<bool>(
            "() => { const r = document.querySelector('.hearth-rows'); return r.scrollHeight > r.clientHeight + 8; }");
        overflows.ShouldBeTrue("the conversation list does not overflow, so this test would prove nothing");
        await page.EvaluateAsync("() => document.querySelector('.hearth-rows').scrollTop = 0");

        var (x, y) = await CentreOfAsync(page, ".hearth-rows");

        // Its first move is past what a long press may drift: a finger still within that for 400 ms picks its row
        // up instead (js/topic-order.js), and in small steps a busy machine took that long to get out of it.
        await DragAsync(cdp, x, y + 40, y - 40, 5, 12, frameMs: 90);

        // The scroll, not half a second of hoping for it. A flick keeps moving after the finger
        // leaves, so how long it takes to leave zero belongs to the machine: half a second is
        // plenty on a quiet one and not always enough on a loaded one, where this failed as the
        // handler swallowing a scroll that was merely late. Waiting for the state itself both
        // returns the moment it arrives and says the same thing on any machine.
        await page.WaitForFunctionAsync(
            "() => document.querySelector('.hearth-rows').scrollTop > 0",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });
    }

    private sealed record Run(
        double Vy,
        string DetentAfterGesture,
        string AimedRow,
        string SelectedAfterTap,
        string Report);

    private sealed record Sheet(IPage Page, ICDPSession Cdp, string Tag, string RowsAtRest);

    private async Task<Sheet> OpenSheetAsync()
    {
        // isMobile is not a synonym for hasTouch: it turns on Chromium's mobile emulation
        // (390x844, DSF 3, hasTouch) and with it the tap heuristics a phone is judged by.
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex(), hasTouch: true, isMobile: true);
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);

        // Topics from earlier runs survive in the stack, so unique names keep "the row I aimed at"
        // and "the row that got selected" from being two different rows with the same text.
        var tag = Guid.NewGuid().ToString("N")[..4];
        await CreateTopicAsync(page, $"Row alpha {tag} answer briefly");
        await CreateTopicAsync(page, $"Row bravo {tag} answer briefly");
        await CreateTopicAsync(page, $"Row delta {tag} answer briefly");
        var rowsAtRest = await WebChatE2ETests.WaitForRowsToStopMovingAsync(page, tag);

        await InstallTapLogAsync(page);
        var cdp = await page.Context.NewCDPSessionAsync(page);
        return new Sheet(page, cdp, tag, rowsAtRest);
    }

    private async Task<Run> GestureThenTapAsync(Sheet sheet, bool fast)
    {
        var (page, cdp, tag, rowsAtRest) = sheet;

        var (travel, steps, gapMs, frameMs) = fast ? _flick : _slide;

        double x, y, vy;
        DateTime swipeStartedAt, releasedAt;
        string gestureLog;
        Settle settle;
        for (var attempt = 1; ; attempt++)
        {
            await EnsurePeekAsync(page);
            // Still, before the handle is measured: a sheet sent back from Full is still sliding down for its
            // transition, and a drag aimed at where the handle was mid-way moved nothing.
            await page.WaitForFunctionAsync(
                "() => { const h = document.querySelector('.hearth'); return h.classList.contains('detent-peek') && h.getAnimations().length === 0; }",
                null, new PageWaitForFunctionOptions { Timeout = 15_000, PollingInterval = 50 });

            // An approval overlay covers the whole viewport and would swallow the gesture, so it has to
            // be gone before the drag — but it rides a fire-and-forget resume chain and a sibling's can
            // land at any moment, including after this point. Sampling the count once therefore reported
            // an overlay that arrived a moment earlier as a defect in the sheet. Dismiss and re-read
            // until the viewport is actually clear, and only then insist on it.
            await WebChatE2ETests.DismissApprovalOverlayAsync(page);
            await Assertions.Expect(page.Locator(".approval-modal-overlay"))
                .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 15_000 });

            // Start on the peek bar's grab handle. _onDown (hearth-sheet.js) refuses to start a drag
            // from a button unless it is `.hearth-handle`, and Chromium's touch adjustment retargets
            // the middle of `.hearth-peek` onto the config trigger — so the handle is the only point
            // on the peek bar from which the sheet actually drags.
            (x, y) = await CentreOfAsync(page, ".hearth-handle");

            swipeStartedAt = DateTime.UtcNow;
            var clockStepped = await DragAsync(cdp, x, y, y - travel, steps, gapMs, frameMs);
            releasedAt = DateTime.UtcNow;

            // A gesture the wall clock stepped under (GestureClock) measured the clock, not the sheet: the
            // app once read -0.017 px/ms off a flick stamped at -2.3. It is made again from the peek it
            // began at: a page of its own and its rows are some twenty seconds.
            if (clockStepped && attempt < 3)
            {
                await WaitForSheetSettledAsync(page);
                await DrainLogAsync(page, "a gesture the clock stepped in");
                continue;
            }

            // Read the app's own velocity the instant the drag released — do not hope, assert.
            vy = await page.EvaluateAsync<double>("() => window.hearthSheet._vy");
            gestureLog = await DrainLogAsync(page, $"GESTURE ({(fast ? "FLICK" : "SLOW SLIDE")}, {travel}px / {steps} steps / {gapMs}ms gap)");
            settle = await WaitForSheetSettledAsync(page);

            // A sheet still sliding when the settle's cap ran out would be aimed at while it moves on, and the
            // row above the aimed one takes the tap: that measures the machine (once in a loaded run the
            // flick alone took eight seconds), so the gesture is made again from the peek.
            if (settle.Settled || attempt == 3)
            {
                break;
            }
        }

        var detentAfterGesture = settle.SheetClass;

        var aim = await AimAtAnUnselectedRowAsync(page, tag);
        // The overlay cleared before the drag can come back during it — a sibling's approval is offered
        // to every page of its person — and then it is what every row hit-tests to. That is a leaked overlay, not the sheet swallowing a tap: clear it and aim
        // again, as the drag's own guard above does.
        if (aim.Name.Length == 0 && await page.Locator(".approval-modal-overlay").CountAsync() > 0)
        {
            await WebChatE2ETests.DismissApprovalOverlayAsync(page);
            aim = await AimAtAnUnselectedRowAsync(page, tag);
        }

        var msSinceRelease = (DateTime.UtcNow - releasedAt).TotalMilliseconds;

        var selected = "<never tapped: no reachable unselected row>";
        var tapLog = "== TAP (not attempted) ==";
        var secondTapLog = "== SECOND TAP (not needed: the first one worked) ==";
        if (aim.Name.Length > 0)
        {
            await page.Touchscreen.TapAsync(aim.X, aim.Y);
            selected = await WaitForSelectionAsync(page, aim.Name);
            tapLog = await DrainLogAsync(page, $"TAP #1 on '{aim.Name}' @{aim.X:0},{aim.Y:0} — {msSinceRelease:0}ms after release");

            // Only when the first tap did nothing: the reporter's symptom is literally "the second
            // tap works", so prove that the identical tap at the identical point now lands.
            if (selected != aim.Name)
            {
                await page.Touchscreen.TapAsync(aim.X, aim.Y);
                var secondSelected = await WaitForSelectionAsync(page, aim.Name);
                secondTapLog = await DrainLogAsync(page,
                    $"TAP #2 on '{aim.Name}' @{aim.X:0},{aim.Y:0} — identical tap, selected now '{secondSelected}'");
            }
        }

        var report = string.Join('\n',
            $"gesture      : {(fast ? "FLICK" : "SLOW SLIDE")} {travel}px over {steps} steps, {gapMs}ms gap, "
                + $"from {x:0},{y:0}, {(releasedAt - swipeStartedAt).TotalMilliseconds:0}ms wall",
            $"app _vy      : {vy:0.000} px/ms  (flick threshold {FlickThreshold})",
            $"settle       : {settle.SheetClass} | transform {settle.Transform} | settled after {settle.ElapsedMs:0}ms"
                + $" ({(settle.Settled ? "stable" : "STILL MOVING at cap")})",
            $"aimed row    : '{aim.Name}' at {aim.X:0},{aim.Y:0} (hit-test said '{aim.Hit}')",
            $"tap fired    : {msSinceRelease:0}ms after touchEnd",
            $"selected now : '{selected}'  (wanted '{aim.Name}')",
            $"rows at rest : {rowsAtRest}",
            "",
            aim.Dump,
            "",
            gestureLog,
            "",
            tapLog,
            "",
            secondTapLog);

        output.WriteLine(report);
        return new Run(
            vy,
            detentAfterGesture,
            aim.Name.Length > 0 ? aim.Name : "<no reachable unselected row>",
            selected,
            report);
    }

    // ---- gesture synthesis -------------------------------------------------------------------

    internal static Dictionary<string, object> Point(double x, double y) =>
        new() { ["x"] = x, ["y"] = y, ["id"] = 1 };

    // touchEnd/touchCancel must carry an EMPTY touchPoints array; touchStart/touchMove must carry
    // at least one. CDP rejects the call otherwise.
    //
    // The timestamp is supplied rather than left to Chromium, and that is what makes the gesture a
    // gesture instead of a measurement of this machine. The app reads its velocity as
    // `(y - lastY) / (e.timeStamp - lastT)` (hearth-sheet.js _onMove), and an unstamped dispatch is stamped on
    // arrival — so the divisor was however long the CDP round trip took. Dispatching the same
    // 37px-per-frame flick on a busy box stretched that divisor until the app measured -0.50 px/ms
    // against a -0.6 threshold and the test failed for having faithfully reported the load. Stamping
    // each frame puts the interval back in the test's hands, where the rest of the gesture already
    // lives.
    internal static Task TouchAsync(
        ICDPSession cdp, string type, double atEpochSeconds, params Dictionary<string, object>[] points) =>
        cdp.SendAsync("Input.dispatchTouchEvent", new Dictionary<string, object>
        {
            ["type"] = type,
            ["touchPoints"] = points,
            ["timestamp"] = atEpochSeconds
        });

    // frameMs is the interval the gesture claims between frames, which is now also the interval the
    // app sees. gapMs is still real waiting, because the sheet's own animation runs on real time.
    // Answers whether the wall clock stepped while it was made, which makes its stamps unreliable.
    internal static async Task<bool> DragAsync(
        ICDPSession cdp, double x, double yFrom, double yTo, int steps, int gapMs, double frameMs)
    {
        var clock = new GestureClock();
        double frame(int i) => clock.At(i * frameMs / 1000.0);

        await TouchAsync(cdp, "touchStart", frame(0), Point(x, yFrom));

        foreach (var i in Enumerable.Range(1, steps))
        {
            await TouchAsync(cdp, "touchMove", frame(i), Point(x, yFrom + (yTo - yFrom) * i / steps));
            if (gapMs > 0)
            {
                await Task.Delay(gapMs);
            }
        }

        await TouchAsync(cdp, "touchEnd", frame(steps + 1));
        return clock.Stepped;
    }

    // ---- instrumentation ---------------------------------------------------------------------

    internal static Task InstallTapLogAsync(IPage page) => page.EvaluateAsync(
        """
        () => {
            window.__taplog = [];
            const desc = el => {
                if (!el) return '<none>';
                const cls = el.className && el.className.baseVal !== undefined
                    ? el.className.baseVal : (el.className || '');
                const row = el.closest ? el.closest('.topic-item') : null;
                const name = row && row.querySelector('.topic-name')
                    ? ' {row:' + row.querySelector('.topic-name').textContent.trim() + '}' : '';
                return el.tagName.toLowerCase()
                    + (String(cls).trim() ? '.' + String(cls).trim().replace(/\s+/g, '.') : '')
                    + name;
            };
            const sheetState = () => {
                const h = window.hearthSheet || {};
                const el = document.querySelector('.hearth');
                const r = el && el.getBoundingClientRect();
                return '\n               sheet: _dragging=' + h._dragging
                    + ' _axisLocked=' + h._axisLocked
                    + ' _rowsMode=' + h._rowsMode
                    + ' _vy=' + (typeof h._vy === 'number' ? h._vy.toFixed(3) : h._vy)
                    + ' class="' + (el ? el.className : '<none>') + '"'
                    + ' rect=' + (r ? [r.left, r.top, r.width, r.height].map(Math.round).join(',') : '<none>')
                    + ' transform=' + (el ? getComputedStyle(el).transform : '<none>');
            };
            const types = ['touchstart', 'touchmove', 'touchend', 'touchcancel',
                           'pointerdown', 'pointermove', 'pointerup', 'pointercancel',
                           'mousedown', 'mouseup', 'click'];
            for (const t of types) {
                document.addEventListener(t, e => {
                    const pt = (e.touches && e.touches[0]) || (e.changedTouches && e.changedTouches[0]) || e;
                    const x = pt.clientX, y = pt.clientY;
                    const hit = typeof x === 'number' && typeof y === 'number'
                        ? document.elementFromPoint(x, y) : null;
                    let line = t.padEnd(12) + ' t=' + Math.round(e.timeStamp)
                        + ' @' + Math.round(x) + ',' + Math.round(y)
                        + ' target=' + desc(e.target)
                        + ' hit=' + desc(hit);
                    if (t === 'pointerdown' || t === 'click') line += sheetState();
                    window.__taplog.push(line);
                }, { capture: true, passive: true });
            }
        }
        """);

    // Drained per phase: a setup click's own `click` in the buffer would otherwise satisfy the
    // very thing this test is looking for.
    internal static async Task<string> DrainLogAsync(IPage page, string label)
    {
        var body = await page.EvaluateAsync<string>(
            """
            () => {
                const sel = document.querySelector('.topic-item.selected .topic-name');
                const out = '  selected=' + (sel ? sel.textContent.trim() : '<none>')
                    + '  hearth="' + document.querySelector('.hearth').className + '"\n  '
                    + (window.__taplog.length ? window.__taplog.join('\n  ') : '<no events>');
                window.__taplog = [];
                return out;
            }
            """);
        return $"== {label} ==\n{body}";
    }

    // ---- page state --------------------------------------------------------------------------

    internal static async Task EnsurePeekAsync(IPage page)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (await page.Locator(".hearth.detent-peek").CountAsync() > 0)
            {
                return;
            }

            await page.Locator(".hearth-handle").First.ClickAsync();

            // The detent lands with the sheet's own 280ms transition. Polled rather than waited
            // out, because a sheet at Full needs two of these to get back down and a flat wait
            // long enough for the worst one is paid on every attempt.
            var settleBy = DateTime.UtcNow.AddMilliseconds(600);
            while (DateTime.UtcNow < settleBy && await page.Locator(".hearth.detent-peek").CountAsync() == 0)
            {
                await page.WaitForTimeoutAsync(50);
            }
        }

        throw new InvalidOperationException("Could not return the hearth sheet to the peek detent");
    }

    internal sealed record Settle(string SheetClass, string Transform, double ElapsedMs, bool Settled);

    // "Reached full and settled": the detent class landed and the composited transform stopped
    // changing. Capped, because the whole point is to tap while the fling Chromium derived from
    // the flick may still be alive — an unbounded wait would tap after it and hide the bug.
    //
    // Two equal reads are not a settle, and taking them for one is how this returns a sheet that is
    // still travelling. The sampler is 40 ms apart and the machine running the suite stalls the main
    // thread for longer than that, so a transition mid-flight reads identical twice; the aim is then
    // taken against a sheet that slides on underneath it, and the row above the aimed one is the one
    // the tap lands on. That failure is indistinguishable from the bug this file exists to catch,
    // which is the worst kind of flake to own.
    //
    // So the browser is asked rather than inferred from: a CSS transition is an animation on the
    // element for as long as it runs, however little of it a stalled sampler managed to see. The
    // repeat count stays on top of that, because a transition that has been committed but has not
    // begun is not yet an animation either.
    internal static async Task<Settle> WaitForSheetSettledAsync(IPage page)
    {
        var started = DateTime.UtcNow;
        var previous = "";
        var unchanged = 0;
        while ((DateTime.UtcNow - started).TotalMilliseconds < 900)
        {
            var state = await ReadSheetAsync(page);
            unchanged = state.Still && state.Transform == previous ? unchanged + 1 : 0;
            if (state.ClassName.Contains("detent-full") && unchanged >= 2)
            {
                return new Settle(
                    state.ClassName, state.Transform, (DateTime.UtcNow - started).TotalMilliseconds, true);
            }

            previous = state.Transform;
            await page.WaitForTimeoutAsync(40);
        }

        var final = await ReadSheetAsync(page);
        return new Settle(
            final.ClassName, final.Transform, (DateTime.UtcNow - started).TotalMilliseconds, false);
    }

    internal sealed record SheetRead(string ClassName, string Transform, bool Still);

    internal static async Task<SheetRead> ReadSheetAsync(IPage page)
    {
        var state = await page.EvaluateAsync<string[]>(
            """
            () => {
                const el = document.querySelector('.hearth');
                // getAnimations covers a CSS transition for its whole life, including the frame
                // before it starts painting, which is exactly the window a sampler cannot see.
                return [el.className, getComputedStyle(el).transform, String(el.getAnimations().length)];
            }
            """);
        return new SheetRead(state[0], state[1], state[2] == "0");
    }

    // Returns an empty Name rather than throwing when nothing is reachable: the dump it carries is
    // the diagnostic, and a thrown exception would take the whole event log down with it.
    internal static async Task<(float X, float Y, string Name, string Hit, string Dump)> AimAtAnUnselectedRowAsync(IPage page, string tag)
    {
        var aim = await page.EvaluateAsync<JsonElement>(
            """
            tag => {
                const desc = el => el
                    ? el.tagName.toLowerCase() + (el.className ? '.' + String(el.className).trim().replace(/\s+/g, '.') : '')
                    : '<null>';
                const lines = [];
                const sheet = document.querySelector('.hearth');
                const rows = document.querySelector('.hearth-rows');
                lines.push('viewport ' + innerWidth + 'x' + innerHeight
                    + ' | hearth "' + (sheet ? sheet.className : '<none>') + '"'
                    + ' rect=' + (sheet ? [sheet.getBoundingClientRect().top,
                                           sheet.getBoundingClientRect().height].map(Math.round).join(',') : '?')
                    + ' | hearth-rows rect=' + (rows ? [rows.getBoundingClientRect().top,
                                                        rows.getBoundingClientRect().height].map(Math.round).join(',') : '?')
                    + ' scrollTop=' + (rows ? rows.scrollTop : '?')
                    + ' scrollHeight=' + (rows ? rows.scrollHeight : '?'));
                let pick = null;
                for (const row of document.querySelectorAll('.topic-item')) {
                    const r = row.getBoundingClientRect();
                    const x = r.x + r.width / 2, y = r.y + r.height / 2;
                    const hit = document.elementFromPoint(x, y);
                    const reachable = !!hit && row.contains(hit);
                    const name = row.querySelector('.topic-name').textContent.trim();
                    lines.push('  row "' + name + '"'
                        + (row.classList.contains('selected') ? ' SELECTED' : '')
                        + ' rect=' + [r.x, r.y, r.width, r.height].map(Math.round).join(',')
                        + ' centre=' + Math.round(x) + ',' + Math.round(y)
                        + ' hit=' + desc(hit)
                        + (reachable ? ' REACHABLE' : ' unreachable'));
                    if (!pick && reachable && name.includes(tag) && !row.classList.contains('selected')) {
                        pick = { x, y, name, hit: desc(hit) };
                    }
                }
                if (!document.querySelectorAll('.topic-item').length) lines.push('  <no .topic-item at all>');
                return { x: pick ? pick.x : -1, y: pick ? pick.y : -1,
                         name: pick ? pick.name : '', hit: pick ? pick.hit : '<none reachable>',
                         dump: '== ROWS AT AIM TIME ==\n' + lines.join('\n') };
            }
            """, tag);
        return ((float)aim.GetProperty("x").GetDouble(),
                (float)aim.GetProperty("y").GetDouble(),
                aim.GetProperty("name").GetString() ?? "",
                aim.GetProperty("hit").GetString() ?? "",
                aim.GetProperty("dump").GetString() ?? "");
    }

    internal static async Task<string> WaitForSelectionAsync(IPage page, string wanted)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var selected = "";
        while (DateTime.UtcNow < deadline)
        {
            selected = await page.EvaluateAsync<string>(
                """
                () => {
                    const n = document.querySelector('.topic-item.selected .topic-name');
                    return n ? n.textContent.trim() : '<none>';
                }
                """);
            if (selected == wanted)
            {
                return selected;
            }

            await page.WaitForTimeoutAsync(100);
        }

        return selected;
    }

    // ---- seeding -----------------------------------------------------------------------------

    internal static async Task CreateTopicAsync(IPage page, string message)
    {
        var chatInput = page.Locator("textarea.chat-input");
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.Locator(".hearth-new:visible").First);
        await Assertions.Expect(chatInput).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 10_000 });
        await chatInput.FillAsync(message);
        await WebChatE2ETests.SendAsync(chatInput);
        await page.Locator(".topic-item", new PageLocatorOptions { HasText = message[..16] })
            .WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
    }

    internal static async Task<(float X, float Y)> CentreOfAsync(IPage page, string selector)
    {
        var box = await page.Locator(selector + ":visible").First.BoundingBoxAsync()
            ?? throw new InvalidOperationException($"{selector} has no bounding box");
        return ((float)(box.X + box.Width / 2), (float)(box.Y + box.Height / 2));
    }
}

// The stamps of one gesture's events, in the gesture's own time, and whether they can be trusted. CDP takes
// an event's time as wall-clock seconds and Chromium turns it into the event's timeStamp by the wall clock's
// offset from its monotonic one as the event arrives. Under load this VM's wall clock steps back by about a
// second every half minute (measured beside a dual run: -1,027 to -1,076 ms, 32 s apart), and a step between
// a stamp and its arrival moves that event by the step: a 100 ms tap was read as a 1,110 ms hold. Each stamp
// is how long ago its moment was on a monotonic clock, written against the wall clock as it is sent, which
// keeps a step between two events out of their gap; one inside an event's flight is only detectable, so a
// gesture the clock stepped under is made again.
internal sealed class GestureClock
{
    private readonly Stopwatch _since = Stopwatch.StartNew();
    private readonly double _wallAtStart = WallSeconds();

    // Evaluate as the event is sent, never ahead of it.
    public double At(double secondsIntoGesture) => WallSeconds() - (_since.Elapsed.TotalSeconds - secondsIntoGesture);

    // Asked once the gesture's last event has been answered.
    public bool Stepped => Math.Abs(WallSeconds() - _wallAtStart - _since.Elapsed.TotalSeconds) > 0.1;

    private static double WallSeconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}