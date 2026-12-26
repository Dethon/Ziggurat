using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// The ordering facts of the tab protocol, asserted through the per-intent methods against faked pages.
//   TabProtocolTests.cs           browsing: acquiring a tab, its races, and whose context it is
//   TabProtocolTests.Stamps.cs    the stamp lease: numbers continue, one stamp per work
//   TabProtocolTests.Walls.cs     the walls a call meets instead of an exception or a wrong page
//   TabProtocolTests.Refs.cs      routing a ref to its tab, and superseding refs
//   TabProtocolTests.Actions.cs   an action's refs, and an action that opens a popup
//   TabProtocolTests.Popups.cs    waiting for a popup, and which tab is current after one
//   TabProtocolTests.Deadline.cs  a work that never finishes
public partial class TabProtocolTests
{
    private static Task<TabOutcome<IPage>> RouteAsync(
        BrowserSessionManager manager, string sessionId, string refString) =>
        manager.OnRefAsync(sessionId, refString, StampPolicy.None, cx => Task.FromResult(cx.Page.Playwright));

    private static async Task StampElementsAsync(BrowserSessionManager manager, string sessionId, int count)
    {
        var stamped = await manager.OnCurrentTabAsync(
            sessionId, StampPolicy.Restamp(RefNamespace.Element),
            async cx =>
            {
                await cx.StampAsync(_ => Task.FromResult(count));
                return true;
            });
        stamped.ShouldBeOfType<TabOutcome<bool>.Ran>();
    }

    // Holds the current tab's lock through the pipeline itself, so a sibling call queues exactly where the
    // races land: between routing (or acquisition) and locking.
    private static async Task<(TaskCompletionSource Release, Task Holder)> HoldCurrentTabAsync(
        BrowserSessionManager manager, string sessionId)
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var holder = manager.OnCurrentTabAsync(sessionId, StampPolicy.None, async _ =>
        {
            entered.SetResult();
            await release.Task;
            return true;
        });
        await entered.Task;
        return (release, holder);
    }

    private static Func<TabWorkContext, Task<string?>> ActThat(Func<TabWorkContext, Task>? effect = null) =>
        async cx =>
        {
            if (effect is not null)
            {
                await effect(cx);
            }

            return null;
        };

    [Fact]
    public async Task ABrowse_RunsItsWorkOnTheAcquiredPage_AndAnswersItsResult()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        IPage? seenPage = null;
        string? seenUrlBefore = null;
        var outcome = await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, cx =>
        {
            seenPage = cx.Page.Playwright;
            seenUrlBefore = cx.UrlBefore;
            return Task.FromResult("answer");
        });

        outcome.ShouldBeOfType<TabOutcome<string>.Ran>().Result.ShouldBe("answer");
        seenPage.ShouldBeSameAs(pages[0].Mock.Object);
        seenUrlBefore.ShouldBe("about:blank");
    }

    [Fact]
    public async Task ASameUrlReBrowse_SupersedesTheRefsTheTabHeld()
    {
        // A re-browse of the same URL reloads the DOM in place, so the refs stamped on the old
        // document must die even though the URL never moved.
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object,
            async cx =>
            {
                await cx.StampAsync(_ => Task.FromResult(3));
                return "first";
            });

        var again = await manager.BrowseAsync("s1", "https://a.test/", ctx.Object,
            _ => Task.FromResult("second"));

        again.ShouldBeOfType<TabOutcome<string>.Ran>();
        pages.Count.ShouldBe(1);
        (await RouteAsync(manager, "s1", "i-1"))
            .ShouldBeOfType<TabOutcome<IPage>.Superseded>().Url.ShouldBe("https://a.test/");
    }

    [Fact]
    public async Task ATabEvictedBetweenAcquisitionAndLocking_GetsAFreshTab_NotAnException()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));

        // The tab's lock is held, so the second browse queues between acquiring and locking it.
        var (release, holder) = await HoldCurrentTabAsync(manager, "s1");
        IPage? ranOn = null;
        var second = manager.BrowseAsync("s1", "https://a.test/", ctx.Object, cx =>
        {
            ranOn = cx.Page.Playwright;
            return Task.FromResult(true);
        });

        // The eviction lands while the browse waits on the lock it will never usefully get.
        await Eventually.Settle();
        pages[0].Closed = true;
        release.SetResult();
        await holder;

        var outcome = await second;

        outcome.ShouldBeOfType<TabOutcome<bool>.Ran>();
        pages.Count.ShouldBe(2);
        ranOn.ShouldBeSameAs(pages[1].Mock.Object);
    }

    [Fact]
    public async Task AcquireExhaustion_AnswersItsRetryableWall_NotAnException()
    {
        // A session churning tabs faster than a browse can hold one: every acquired page is
        // already closed by the time the lock lands. Saying so beats joining the churn.
        var (ctx, pages) = TabPoolFakes.CreateContext(pagesStartClosed: true);
        await using var manager = new BrowserSessionManager();

        var ran = false;
        var outcome = await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        });

        outcome.ShouldBeOfType<TabOutcome<bool>.AcquireExhausted>();
        ran.ShouldBeFalse();
        pages.Count.ShouldBe(3);
    }

    [Fact]
    public async Task ASessionRemovedWhileABrowseQueuedOnItsTab_StillAnswersRatherThanThrowing()
    {
        // The session dying under a queued browse — a reconnect's Clear, a prune — is the same
        // family of race as an eviction: it must answer through the outcome union, never throw.
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));

        var (release, holder) = await HoldCurrentTabAsync(manager, "s1");
        var queued = manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await Eventually.Settle();

        manager.Remove("s1");
        release.SetResult();
        await holder;

        (await queued).ShouldBeOfType<TabOutcome<bool>.Ran>();
    }

    // A tab belongs to the browser context it opened in for life, and only a browse addressed to
    // that context may reuse it: a page open in one person's context answering another's browse
    // would hand one person's session to the other.
    [Fact]
    public async Task AUrlOpenInOneContext_IsNotReusedForABrowseAddressedToAnother()
    {
        var (anonymous, anonymousPages) = TabPoolFakes.CreateContext();
        var (person, personPages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", anonymous.Object, _ => Task.FromResult(true));
        IPage? ranOn = null;
        await manager.BrowseAsync("s1", "https://a.test/", person.Object, cx =>
        {
            ranOn = cx.Page.Playwright;
            return Task.FromResult(true);
        });

        personPages.ShouldHaveSingleItem();
        ranOn.ShouldBeSameAs(personPages[0].Mock.Object);

        // And the same context still reuses its own.
        await manager.BrowseAsync("s1", "https://a.test/", anonymous.Object, _ => Task.FromResult(true));
        anonymousPages.ShouldHaveSingleItem();
    }
}