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
    private Task OpenedAsync(SteppedSite.Serve window, Action<string, WebActionResult> check, TimeSpan? patience = null) =>
        SteppedSite.WithAsync(fixture, new()
        {
            ["/shop"] = (_, _) => new("<h1>Shop</h1><button onclick=\"window.open('/window')\">Pay</button>"),
            ["/window"] = window,
            ["/bank"] = (_, _) => new(
                SteppedSite.DrawnInSteps("<h1>Your bank</h1><button>Confirm</button>"), After: TimeSpan.FromSeconds(1)),
            ["/never"] = (_, _) => null
        }, async (browser, site, sessionId, snapshot) =>
        {
            var opened = await browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Pay")));

            opened.Status.ShouldBe(WebActionStatus.Success, opened.ErrorMessage);
            check(site, opened);
        }, "/shop", patience);

    [Trait("Category", "External")]
    [SkippableFact]
    public Task AWindowThatSendsItselfOn_IsFollowed_AndReadOnceItIsDrawn() => OpenedAsync(
        (_, _) => new("<h1>Taking you to your bank</h1><script>setTimeout(() => location.replace('/bank'))</script>"),
        (site, opened) =>
        {
            opened.Url.ShouldBe($"{site}/bank");
            opened.NavigationOccurred.ShouldBeTrue();
            opened.PageText.ShouldNotBeNull().Text.ShouldContain("Your bank");
            RefOf(opened.Snapshot, "Confirm").ShouldNotBeNull();
        });

    [Trait("Category", "External")]
    [SkippableFact]
    public Task AWindowWhoseNextPageNeverAnswers_IsReadAsItStands_AndSaysSo() => OpenedAsync(
        (_, _) => new("<h1>Taking you to your bank</h1><script>setTimeout(() => { location.href = '/never'; })</script>"),
        (site, opened) =>
        {
            opened.Url.ShouldBe($"{site}/window");
            opened.NavigationOccurred.ShouldBeTrue();
            opened.Snapshot.ShouldNotBeNull().ShouldContain("Taking you to your bank");
            opened.Note.ShouldNotBeNull().ShouldContain("has not answered");
        }, StalledSite.Deadline);
}