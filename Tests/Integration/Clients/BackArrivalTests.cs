using System.Diagnostics;
using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// Back is one more way to arrive at a page. It answered the moment the document was there: a page that sent
// itself on was told as where it had been, one still being drawn as an empty one, and neither a check in the
// page's place nor the server's refusal was said at all.
[Collection(PlaywrightCollections.IsolatedSessionsH)]
public class BackArrivalTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableFact]
    public Task Back_ArrivesAtAPageLikeAnyAction() => SideBySide.RunAsync(
        APageThatSendsItselfOn_IsFollowed,
        APageStillBeingDrawn_IsReadOnceItIs,
        ACheckThatClearsItself_IsWaitedOut,
        APageThatReloadsItselfAtOnce_IsToldByItsSecondAnswer,
        AWallAndTheServersRefusal_AreTold,
        APageThatNeverAnswers_IsWaitedForOnce_AndThePageLeftStandingIsRead,
        ABackThatReplacesNoDocument_KeepsItsRefs);

    private const string Lamps = "<main><h1>Lamps</h1><p>All our lamps are in stock.</p></main>";

    // What the page gone back to is the second time: the first, it is a plain page that leads on.
    private Task GoneBackAsync(
        Func<string?, SteppedSite.Page?> second, Func<string, WebActionResult, Task> check, TimeSpan? patience = null) =>
        SteppedSite.WithAsync(fixture, new()
        {
            ["/shop"] = (visit, cookie) => visit == 1 ? new(Lamps + "<a href=\"/lamp\">One lamp</a>") : second(cookie),
            ["/lamp"] = (_, _) => new("<h1>One lamp</h1>"),
            ["/moved"] = (_, _) => new("<main><h1>We have moved</h1></main>", After: TimeSpan.FromSeconds(1))
        }, async (browser, site, sessionId, snapshot) =>
        {
            var on = await browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "One lamp")));
            on.Url.ShouldBe($"{site}/lamp", on.ErrorMessage);

            var back = await browser.ActionAsync(new WebActionRequest(sessionId, Action: WebActionType.Back));

            back.Status.ShouldBe(WebActionStatus.Success, back.ErrorMessage);
            await check(site, back);
        }, "/shop", patience);

    private Task APageThatSendsItselfOn_IsFollowed() => GoneBackAsync(
        _ => new("<h1>One moment</h1><script>setTimeout(() => location.replace('/moved'))</script>"),
        (site, back) =>
        {
            back.Url.ShouldBe($"{site}/moved");
            back.NavigationOccurred.ShouldBeTrue();
            back.PageText.ShouldNotBeNull().Text.ShouldContain("We have moved");
            back.Snapshot.ShouldNotBeNull().ShouldContain("We have moved");
            return Task.CompletedTask;
        });

    private Task APageStillBeingDrawn_IsReadOnceItIs() => GoneBackAsync(
        _ => new(SteppedSite.DrawnInSteps("<button>Desk lamp</button>")),
        (_, back) =>
        {
            RefOf(back.Snapshot, "Desk lamp").ShouldNotBeNull();
            back.PageText.ShouldNotBeNull().Text.ShouldContain("Desk lamp");
            return Task.CompletedTask;
        });

    private Task ACheckThatClearsItself_IsWaitedOut() => GoneBackAsync(
        cookie => cookie?.Contains("cf_clearance") is true
            ? new(Lamps)
            : new(
                """
                <h1>Checking</h1><script>window._cf_chl_opt = {};
                setTimeout(() => { document.cookie = 'cf_clearance=1; path=/'; location.reload(); }, 1200);</script>
                """, 403),
        (site, back) =>
        {
            back.Url.ShouldBe($"{site}/shop");
            back.Wall.ShouldBeNull();
            back.HttpStatus.ShouldBe(200);
            back.PageText.ShouldNotBeNull().Text.ShouldContain("All our lamps are in stock.");
            return Task.CompletedTask;
        });

    // Followed as any page sent on, though to the address it had: the first answer is not the page's that stands.
    private Task APageThatReloadsItselfAtOnce_IsToldByItsSecondAnswer() => GoneBackAsync(
        cookie => cookie?.Contains("seen") is true
            ? new(Lamps)
            : new("<h1>One moment</h1><script>setTimeout(() => { document.cookie = 'seen=1; path=/'; location.reload(); })</script>", 403),
        (site, back) =>
        {
            back.Url.ShouldBe($"{site}/shop");
            back.PageText.ShouldNotBeNull().Text.ShouldContain("All our lamps are in stock.");
            back.HttpStatus.ShouldBe(200);
            return Task.CompletedTask;
        });

    private Task AWallAndTheServersRefusal_AreTold() => GoneBackAsync(
        _ => new("<h1>Press &amp; Hold</h1><div id=\"px-captcha\" style=\"width:200px;height:60px\"></div>", 403),
        (_, back) =>
        {
            back.Wall.ShouldBe(new BotWall("HUMAN", BotWallKind.Person));
            back.HttpStatus.ShouldBe(403);
            return Task.CompletedTask;
        });

    // Told as a click whose page never answers: the page left standing is read, and the answer says why.
    private async Task APageThatNeverAnswers_IsWaitedForOnce_AndThePageLeftStandingIsRead()
    {
        var watch = Stopwatch.StartNew();
        await GoneBackAsync(
            _ => null,
            (site, back) =>
            {
                back.Url.ShouldBe($"{site}/lamp");
                back.NavigationOccurred.ShouldBeFalse();
                back.Note.ShouldNotBeNull().ShouldContain("has not answered");
                back.Snapshot.ShouldNotBeNull().ShouldContain("One lamp");
                return Task.CompletedTask;
            }, StalledSite.Deadline);

        // Playwright's own thirty seconds for a step back would pass it.
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(25));
    }

    // Nothing to go back to, or a step within one document: no new page, so what was numbered stays so.
    private Task ABackThatReplacesNoDocument_KeepsItsRefs() => SteppedSite.WithAsync(fixture, new()
    {
        ["/app"] = (_, _) => new(
            """
            <button onclick="history.pushState({}, '', '/app/two')">Go deeper</button>
            <button onclick="this.textContent = 'Pressed'">Press</button>
            """)
    }, async (browser, site, sessionId, snapshot) =>
    {
        var press = RefOf(snapshot, "Press");

        var nowhere = await browser.ActionAsync(new WebActionRequest(sessionId, Action: WebActionType.Back));
        nowhere.Status.ShouldBe(WebActionStatus.Success, nowhere.ErrorMessage);
        nowhere.Url.ShouldBe($"{site}/app");
        nowhere.NavigationOccurred.ShouldBeFalse();
        nowhere.PageText.ShouldBeNull();
        nowhere.Note.ShouldBeNull();
        RefOf(nowhere.Snapshot, "Press").ShouldBe(press);

        var deeper = await browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Go deeper")));
        deeper.Url.ShouldBe($"{site}/app/two", deeper.ErrorMessage);

        var within = await browser.ActionAsync(new WebActionRequest(sessionId, Action: WebActionType.Back));
        within.Status.ShouldBe(WebActionStatus.Success, within.ErrorMessage);
        within.Url.ShouldBe($"{site}/app");
        within.NavigationOccurred.ShouldBeTrue();
        within.HttpStatus.ShouldBeNull();
        RefOf(within.Snapshot, "Press").ShouldBe(press);

        var pressed = await browser.ActionAsync(new WebActionRequest(sessionId, press));
        pressed.Status.ShouldBe(WebActionStatus.Success, pressed.ErrorMessage);
        pressed.Snapshot.ShouldNotBeNull().ShouldContain("Pressed");
    }, "/app");
}