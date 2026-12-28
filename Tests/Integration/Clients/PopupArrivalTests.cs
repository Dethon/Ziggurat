using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A window a click opened is arrived at like any other page. It was read as soon as its document was there: one
// that sent itself on, as a sign-in or a payment window does, was answered with the page it was leaving.
[Collection(PlaywrightCollections.IsolatedSessionsF)]
public class PopupArrivalTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableFact]
    public Task AWindowAClickOpened_IsArrivedAtLikeAnyPage() => SideBySide.RunAsync(
        AWindow_IsFollowedWhereItSendsItself_WaitedForWhileSlow_AndNoStalledOneOnceItCameToNothing,
        AWindowThatNeverAnswers_IsReadAsItStands_OrLeavesThePageThatOpenedIt_AndSaysSo);

    private const string TakingYouThere = "<h1>Taking you to your bank</h1>";

    // Every window is opened from the one shop, whose tab its buttons' refs lead back to.
    private Task OpenedAsync(TimeSpan? patience, params (string Window, Action<string, WebActionResult> Check)[] windows) =>
        SteppedSite.WithAsync(fixture, new()
        {
            ["/shop"] = (_, _) => new("<h1>Shop</h1>" + string.Concat(
                windows.Select(opened => $"<button onclick=\"window.open('/{opened.Window}')\">Pay {opened.Window}</button>"))),
            ["/sent-on"] = (_, _) => new(TakingYouThere + "<script>setTimeout(() => location.replace('/bank'))</script>"),
            ["/bank"] = (_, _) => new(
                SteppedSite.DrawnInSteps("<h1>Your bank</h1><button>Confirm</button>"), After: TimeSpan.FromSeconds(1)),
            ["/slow"] = (_, _) => new("<h1>Your bank</h1>", After: TimeSpan.FromSeconds(4)),
            ["/nothing"] = (_, _) => new("", 204),
            ["/sent-nowhere"] = (_, _) => new(TakingYouThere + "<script>setTimeout(() => { location.href = '/never'; })</script>"),
            ["/never"] = (_, _) => null
        }, async (browser, site, sessionId, snapshot) =>
        {
            foreach (var (window, check) in windows)
            {
                var opened = await browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, $"Pay {window}")));

                opened.Status.ShouldBe(WebActionStatus.Success, $"{window}: {opened.ErrorMessage}");
                check(site, opened);
            }
        }, "/shop", patience);

    private Task AWindow_IsFollowedWhereItSendsItself_WaitedForWhileSlow_AndNoStalledOneOnceItCameToNothing() => OpenedAsync(null,
        ("sent-on", (site, opened) =>
        {
            opened.Url.ShouldBe($"{site}/bank");
            opened.NavigationOccurred.ShouldBeTrue();
            opened.PageText.ShouldNotBeNull().Text.ShouldContain("Your bank");
            RefOf(opened.Snapshot, "Confirm").ShouldNotBeNull();
        }
    ),
        // The browser tells of a window only once its first page answers: until then the click looked like one that
        // did nothing, and was answered so a second and a half on.
        ("slow", (site, opened) =>
        {
            opened.Url.ShouldBe($"{site}/slow");
            opened.PageText.ShouldNotBeNull().Text.ShouldContain("Your bank");
            opened.Note.ShouldBeNull();
        }
    ),
        // A server with nothing to show: the browser drops the window, and nobody is still to answer.
        ("nothing", (site, opened) =>
        {
            opened.Url.ShouldBe($"{site}/shop");
            opened.Note.ShouldBeNull();
        }
    ));

    private Task AWindowThatNeverAnswers_IsReadAsItStands_OrLeavesThePageThatOpenedIt_AndSaysSo() => OpenedAsync(StalledSite.Deadline,
        ("sent-nowhere", (site, opened) =>
        {
            opened.Url.ShouldBe($"{site}/sent-nowhere");
            opened.NavigationOccurred.ShouldBeTrue();
            opened.Snapshot.ShouldNotBeNull().ShouldContain("Taking you to your bank");
            opened.Note.ShouldNotBeNull().ShouldContain("has not answered");
        }
    ),
        ("never", (site, opened) =>
        {
            opened.Url.ShouldBe($"{site}/shop");
            opened.NavigationOccurred.ShouldBeFalse();
            opened.Note.ShouldNotBeNull().ShouldContain("has not answered");
            opened.Look.ShouldBeNull();
        }
    ));
}