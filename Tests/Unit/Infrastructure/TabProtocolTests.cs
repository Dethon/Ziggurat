using Infrastructure.Clients.Browser;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// The ordering facts of the tab protocol, asserted through the per-intent methods against faked
// pages. These are the sequencing bugs the old verb-driven suite could never see, because that
// suite performed the sequencing itself.
public class TabProtocolTests
{
    private static Task<TabOutcome<IPage>> RouteAsync(
        BrowserSessionManager manager, string sessionId, string refString) =>
        manager.OnRefAsync(sessionId, refString, StampPolicy.None, cx => Task.FromResult(cx.Page));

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

    // Holds the current tab's lock through the pipeline itself, so a sibling call queues exactly
    // where the historical races landed: between routing (or acquisition) and locking.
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

    [Fact]
    public async Task ABrowse_RunsItsWorkOnTheAcquiredPage_AndAnswersItsResult()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        IPage? seenPage = null;
        string? seenUrlBefore = null;
        var outcome = await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, cx =>
        {
            seenPage = cx.Page;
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
    public async Task TheLease_CommitsWithTheWorkReportedCount_AndNumbersContinue()
    {
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object,
            async cx =>
            {
                await cx.StampAsync(start =>
                {
                    start.ShouldBe(1);
                    return Task.FromResult(3);
                });
                return true;
            });

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object,
            async cx =>
            {
                await cx.StampAsync(start =>
                {
                    // The session's numbers continue where the first stamp stopped.
                    start.ShouldBe(4);
                    return Task.FromResult(2);
                });
                return true;
            });

        // The re-browse superseded the old range before registering its own.
        (await RouteAsync(manager, "s1", "i-2")).ShouldBeOfType<TabOutcome<IPage>.Superseded>();
        (await RouteAsync(manager, "s1", "i-4")).ShouldBeOfType<TabOutcome<IPage>.Ran>();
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
            ranOn = cx.Page;
            return Task.FromResult(true);
        });

        // The eviction lands while the browse waits on the lock it will never usefully get.
        await Eventually.Settle();
        pages[0].Closed = true;
        release.SetResult();
        await holder;

        var outcome = await second;

        // The dead tab was dropped and the browse ran on a fresh page instead of throwing.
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
    public async Task TheClosedWall_WinsOverTheWorksOwnAnswer()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        var outcome = await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ =>
        {
            pages[0].Closed = true;
            return Task.FromResult("the work's own answer");
        });

        outcome.ShouldBe(new TabOutcome<string>.Closed("https://a.test/"));
    }

    [Fact]
    public async Task AWorkThrowingClosedText_WithTheTabDead_AnswersTheClosedWall()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        var outcome = await manager.BrowseAsync<bool>("s1", "https://a.test/", ctx.Object, _ =>
        {
            pages[0].Closed = true;
            throw new PlaywrightException("Target page, context or browser has been closed");
        });

        outcome.ShouldBe(new TabOutcome<bool>.Closed("https://a.test/"));
    }

    [Fact]
    public async Task AWorkThrowingClosedText_WithTheTabAlive_LetsTheConnectionDeathEscape()
    {
        // The same exception text with the page still open is the whole connection dying — the
        // browser above owns reconnecting, so it must see the exception, not a wall.
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await Should.ThrowAsync<PlaywrightException>(() =>
            manager.BrowseAsync<bool>("s1", "https://a.test/", ctx.Object,
                _ => throw new PlaywrightException("Target page, context or browser has been closed")));
    }

    [Fact]
    public async Task ARefLessCallWithNoSession_AnswersNoSession()
    {
        await using var manager = new BrowserSessionManager();

        var outcome = await manager.OnCurrentTabAsync(
            "nobody", StampPolicy.None, _ => Task.FromResult(true));

        outcome.ShouldBe(new TabOutcome<bool>.NoSession());
    }

    [Fact]
    public async Task ACurrentTabAlreadyClosed_AnswersTheClosedWall_NotNoSession()
    {
        // The session is alive; only the tab died. Answering "no session" here was one of the
        // three drifted spellings — the wall names the page to browse again instead.
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        pages[0].Closed = true;

        var outcome = await manager.OnCurrentTabAsync(
            "s1", StampPolicy.None, _ => Task.FromResult(true));

        outcome.ShouldBe(new TabOutcome<bool>.Closed("https://a.test/"));
    }

    [Fact]
    public async Task ACallAddressedToAUrlNoTabHolds_AnswersAddressedTabGone()
    {
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));

        var ran = false;
        var outcome = await manager.OnUrlAsync("s1", "https://gone.test/", ctx.Object, StampPolicy.None, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        });

        // Never silently built from another page: the work must not have run anywhere.
        outcome.ShouldBe(new TabOutcome<bool>.AddressedTabGone("https://gone.test/"));
        ran.ShouldBeFalse();
    }

    [Fact]
    public async Task ACallAddressedToATabReNavigatedWhileQueued_RefusesRatherThanAnsweringTheWrongPage()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        // Asked for a.test, landed on b.test — so a later browse of b.test reuses this tab.
        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ =>
        {
            pages[0].Url = "https://b.test/";
            return Task.FromResult(true);
        });

        var (release, holder) = await HoldCurrentTabAsync(manager, "s1");
        var ran = false;
        var queued = manager.OnUrlAsync("s1", "https://a.test/", ctx.Object, StampPolicy.None, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        });
        await Eventually.Settle();

        // While the call queues on the lock, a browse of b.test reuses the tab: its acquisition
        // re-addresses the tab under the pool gate, so neither the address it was asked with nor
        // the one it landed on says a.test any more.
        var rebrowse = manager.BrowseAsync("s1", "https://b.test/", ctx.Object, _ => Task.FromResult(true));
        await Eventually.Settle();
        release.SetResult();
        await holder;
        (await rebrowse).ShouldBeOfType<TabOutcome<bool>.Ran>();

        (await queued).ShouldBe(new TabOutcome<bool>.AddressedTabGone("https://a.test/"));
        ran.ShouldBeFalse();
    }

    [Fact]
    public async Task ANonNavigatingWork_LeavesTheOtherNamespacesRangesRouting()
    {
        // A snapshot restamps its own namespace, but a work that does not move the URL must not
        // unmake the tab's other handles — the image refs stay routable.
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object,
            async cx =>
            {
                await cx.StampAsync(_ => Task.FromResult(2));
                return true;
            });

        await StampElementsAsync(manager, "s1", 3);

        (await RouteAsync(manager, "s1", "i-1")).ShouldBeOfType<TabOutcome<IPage>.Ran>();
        (await RouteAsync(manager, "s1", "e-1")).ShouldBeOfType<TabOutcome<IPage>.Ran>();

        // A second restamp renumbers its own namespace — and only its own.
        await StampElementsAsync(manager, "s1", 3);

        (await RouteAsync(manager, "s1", "e-1")).ShouldBeOfType<TabOutcome<IPage>.Superseded>();
        (await RouteAsync(manager, "s1", "i-1")).ShouldBeOfType<TabOutcome<IPage>.Ran>();
    }

    [Fact]
    public async Task AWorkThatMovesTheUrl_SupersedesEverythingTheTabStamped()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object,
            async cx =>
            {
                await cx.StampAsync(_ => Task.FromResult(2));
                return true;
            });

        await manager.OnCurrentTabAsync("s1", StampPolicy.None, _ =>
        {
            pages[0].Url = "https://a.test/other";
            return Task.FromResult(true);
        });

        // The wall names where the tab went, so the caller can be told to go back rather than
        // to browse the ref's page anew.
        var superseded = (await RouteAsync(manager, "s1", "i-1")).ShouldBeOfType<TabOutcome<IPage>.Superseded>();
        superseded.Url.ShouldBe("https://a.test/");
        superseded.CurrentUrl.ShouldBe("https://a.test/other");
    }

    [Fact]
    public async Task ARef_RunsItsWorkOnTheTabThatStampedIt_NotTheCurrentOne()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 2);
        await manager.BrowseAsync("s1", "https://b.test/", ctx.Object, _ => Task.FromResult(true));

        IPage? ranOn = null;
        var outcome = await manager.OnRefAsync("s1", "e-1", StampPolicy.None, cx =>
        {
            ranOn = cx.Page;
            return Task.FromResult(true);
        });

        outcome.ShouldBeOfType<TabOutcome<bool>.Ran>();
        ranOn.ShouldBeSameAs(pages[0].Mock.Object);
    }

    [Fact]
    public async Task ASupersededRef_AnswersItsWall_WithoutRunningTheWork()
    {
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 2);
        await StampElementsAsync(manager, "s1", 2);

        var ran = false;
        var outcome = await manager.OnRefAsync("s1", "e-1", StampPolicy.None, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        });

        outcome.ShouldBeOfType<TabOutcome<bool>.Superseded>().Url.ShouldBe("https://a.test/");
        ran.ShouldBeFalse();
    }

    [Fact]
    public async Task ARefWhoseTabWasEvictedBetweenRoutingAndLocking_AnswersTheClosedWall()
    {
        // The historical race: routing found a live tab, and the eviction landed before the lock.
        // The under-lock re-check answers the closed wall — never a crash, never a wrong page.
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 2);

        var (release, holder) = await HoldCurrentTabAsync(manager, "s1");
        var ran = false;
        var queued = manager.OnRefAsync("s1", "e-1", StampPolicy.None, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        });

        await Eventually.Settle();
        pages[0].Closed = true;
        release.SetResult();
        await holder;

        (await queued).ShouldBe(new TabOutcome<bool>.Closed("https://a.test/"));
        ran.ShouldBeFalse();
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
    public async Task AnActionThatDoesNotMoveTheUrl_LeavesEarlierRangesRouting()
    {
        // The augment pass: same-URL DOM churn keeps the refs the model is mid-flow with alive,
        // so a four-field form survives its first fill.
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 3);

        var outcome = await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(),
            answer: async cx =>
            {
                cx.AugmentRefs.ShouldBeTrue();
                await cx.StampAsync(_ => Task.FromResult(2));
                return "acted";
            },
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("popup")));

        outcome.ShouldBeOfType<TabOutcome<string>.Ran>().PopupAnswered.ShouldBeFalse();
        (await RouteAsync(manager, "s1", "e-1")).ShouldBeOfType<TabOutcome<IPage>.Ran>();
        (await RouteAsync(manager, "s1", "e-4")).ShouldBeOfType<TabOutcome<IPage>.Ran>();
    }

    [Fact]
    public async Task AnActionThatMovesTheUrl_SupersedesTheTabsEarlierRanges()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 3);

        var outcome = await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(_ =>
            {
                pages[0].Url = "https://a.test/next";
                return Task.CompletedTask;
            }),
            answer: async cx =>
            {
                cx.AugmentRefs.ShouldBeFalse();
                await cx.StampAsync(_ => Task.FromResult(2));
                return "acted";
            },
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("popup")));

        outcome.ShouldBeOfType<TabOutcome<string>.Ran>();
        (await RouteAsync(manager, "s1", "e-1")).ShouldBeOfType<TabOutcome<IPage>.Superseded>();
        (await RouteAsync(manager, "s1", "e-4")).ShouldBeOfType<TabOutcome<IPage>.Ran>();
    }

    [Fact]
    public async Task AnActionThatOpenedAPopup_AnswersFromThePopup()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);
        var popupPage = FakePage.Create("https://popup.test/window");

        IPage? answeredFrom = null;
        var outcome = await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(_ =>
            {
                // The click's popup event fires mid-act, adopting the page against the acting tab.
                pages[0].RaisePopup(popupPage);
                return Task.CompletedTask;
            }),
            answer: _ => Task.FromResult("from the acting tab"),
            popup: new PopupAnswer<string>(StampPolicy.Restamp(RefNamespace.Element), cx =>
            {
                answeredFrom = cx.Page;
                return Task.FromResult("from the popup");
            }));

        var ran = outcome.ShouldBeOfType<TabOutcome<string>.Ran>();
        ran.PopupAnswered.ShouldBeTrue();
        ran.Result.ShouldBe("from the popup");
        answeredFrom.ShouldBeSameAs(popupPage.Mock.Object);
    }

    [Fact]
    public async Task AnActThatNavigatesTheActingTabAndOpensAPopup_StillSupersedesTheActingTabsRanges()
    {
        // The popup's answer replaces the acting tab's, not its bookkeeping: a click that moved
        // the acting tab too must still unmake the refs stamped on the document it left.
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 2);
        var popupPage = FakePage.Create("https://popup.test/window");

        var outcome = await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(_ =>
            {
                pages[0].Url = "https://a.test/moved";
                pages[0].RaisePopup(popupPage);
                return Task.CompletedTask;
            }),
            answer: _ => Task.FromResult("from the acting tab"),
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("from the popup")));

        outcome.ShouldBeOfType<TabOutcome<string>.Ran>().PopupAnswered.ShouldBeTrue();
        (await RouteAsync(manager, "s1", "e-1")).ShouldBeOfType<TabOutcome<IPage>.Superseded>();

        // The popup answered, so the popup — not the re-touched acting tab — stays current.
        (await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.Page)))
            .ShouldBeOfType<TabOutcome<IPage>.Ran>().Result.ShouldBeSameAs(popupPage.Mock.Object);
    }

    // The browser reports a popup only once the new page says it is ready, which can be well after
    // the click that opened it has returned; an act that waits for one is answered from it the
    // moment it is adopted, not after the wait runs out.
    [Fact]
    public async Task APopupAdoptedWhileTheActWaitsForIt_EndsTheWaitAndAnswersTheAction()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        var clock = new ArmedClock();
        await using var manager = new BrowserSessionManager(clock);
        var grace = TimeSpan.FromSeconds(7);

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);
        var popupPage = FakePage.Create("https://popup.test/window");

        bool? arrived = null;
        var outcome = await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(async cx =>
            {
                var waiting = cx.WaitForPopupAsync(grace);
                await clock.WaitUntilArmedAsync(grace);
                pages[0].RaisePopup(popupPage);
                arrived = await waiting;
            }),
            answer: _ => Task.FromResult("from the acting tab"),
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("from the popup")));

        arrived.ShouldBe(true);
        var ran = outcome.ShouldBeOfType<TabOutcome<string>.Ran>();
        ran.PopupAnswered.ShouldBeTrue();
        ran.Result.ShouldBe("from the popup");
    }

    [Fact]
    public async Task AWaitForAPopupThatNeverComes_GivesUpAtTheGrace()
    {
        var (ctx, _) = TabPoolFakes.CreateContext();
        var clock = new ArmedClock();
        await using var manager = new BrowserSessionManager(clock);
        var grace = TimeSpan.FromSeconds(7);

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);

        bool? arrived = null;
        var outcome = await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(async cx =>
            {
                var waiting = cx.WaitForPopupAsync(grace);
                await clock.AdvancePastAsync(grace);
                arrived = await waiting;
            }),
            answer: _ => Task.FromResult("from the acting tab"),
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("from the popup")));

        arrived.ShouldBe(false);
        var ran = outcome.ShouldBeOfType<TabOutcome<string>.Ran>();
        ran.PopupAnswered.ShouldBeFalse();
        ran.Result.ShouldBe("from the acting tab");
    }

    [Fact]
    public async Task AStalePendingPopup_DoesNotEndALaterActsWait()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        var clock = new ArmedClock();
        await using var manager = new BrowserSessionManager(clock);
        var grace = TimeSpan.FromSeconds(7);

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);

        // Adopted by an earlier, unrelated call: it must not read as this act's popup.
        pages[0].RaisePopup(FakePage.Create("https://popup.test/window"));

        bool? arrived = null;
        await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(async cx =>
            {
                var waiting = cx.WaitForPopupAsync(grace);
                await clock.AdvancePastAsync(grace);
                arrived = await waiting;
            }),
            answer: _ => Task.FromResult("from the acting tab"),
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("from the popup")));

        arrived.ShouldBe(false);
    }

    [Fact]
    public async Task APopupAdoptedWhileTheActingTabAnswers_StaysTheCurrentTab()
    {
        // A loaded browser reports a click's popup after the grace: the action answers from the
        // acting tab, and its tail must not take "current" back from the popup it opened.
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        var popup = FakePage.Create("https://popup.test/window");

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);

        await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(),
            answer: _ =>
            {
                pages[0].RaisePopup(popup);
                return Task.FromResult("from the acting tab");
            },
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("from the popup")));

        var current = await manager.OnCurrentTabAsync(
            "s1", StampPolicy.None, cx => Task.FromResult(cx.Page));
        current.ShouldBe(new TabOutcome<IPage>.Ran(popup.Mock.Object));
    }

    [Fact]
    public async Task APopupThatClosedItselfBeforeTheActingTabsTail_HandsCurrentBackToTheOpener()
    {
        // A login window that shuts once it has done its work: adopted while the click answered,
        // gone before the click's tail. Current is the opener again, never a page that is closed.
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        var popup = FakePage.Create("https://popup.test/window");

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);

        await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(),
            answer: _ =>
            {
                pages[0].RaisePopup(popup);
                popup.Closed = true;
                return Task.FromResult("from the acting tab");
            },
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("from the popup")));

        (await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.Page)))
            .ShouldBe(new TabOutcome<IPage>.Ran(pages[0].Mock.Object));
    }

    [Fact]
    public async Task APopupAdoptedWhileRefLessCallsQueueOnTheOpener_IsWhereTheyRun_AndStaysCurrent()
    {
        // A ref-less call reads "current" before it waits for that tab's lock. The popup adopted
        // while it waits is current by the time it runs, and the call that held the lock must not
        // hand current back to the opener as it finishes.
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        var popup = FakePage.Create("https://popup.test/window");

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        var (release, holder) = await HoldCurrentTabAsync(manager, "s1");
        var queued = manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.Page));
        await Eventually.Settle();

        pages[0].RaisePopup(popup);
        release.SetResult();
        await holder;

        (await queued).ShouldBe(new TabOutcome<IPage>.Ran(popup.Mock.Object));
        (await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.Page)))
            .ShouldBe(new TabOutcome<IPage>.Ran(popup.Mock.Object));
    }

    [Fact]
    public async Task AStalePendingPopupFromAnEarlierCall_DoesNotDivertTheAction()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);

        // A popup adopted by an earlier, unrelated call is still pending on the tab.
        pages[0].RaisePopup(FakePage.Create("https://popup.test/window"));

        var outcome = await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(),
            answer: _ => Task.FromResult("from the acting tab"),
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("from the popup")));

        var ran = outcome.ShouldBeOfType<TabOutcome<string>.Ran>();
        ran.PopupAnswered.ShouldBeFalse();
        ran.Result.ShouldBe("from the acting tab");
    }

    [Fact]
    public async Task APopupClosedBeforeItCouldAnswer_FallsBackToTheActingTab()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);
        var popupPage = FakePage.Create("https://popup.test/window");

        var outcome = await manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(_ =>
            {
                pages[0].RaisePopup(popupPage);
                popupPage.Closed = true;
                return Task.CompletedTask;
            }),
            answer: _ => Task.FromResult("from the acting tab"),
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("from the popup")));

        var ran = outcome.ShouldBeOfType<TabOutcome<string>.Ran>();
        ran.PopupAnswered.ShouldBeFalse();
        ran.Result.ShouldBe("from the acting tab");
    }

    [Fact]
    public async Task OneTabDyingMidAction_IsThatTabsClosedWall_NeverTheConnectionDying()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);
        await manager.BrowseAsync("s1", "https://b.test/", ctx.Object, _ => Task.FromResult(true));

        var outcome = await manager.OnRefAsync<string>(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            act: _ =>
            {
                pages[0].Closed = true;
                throw new PlaywrightException("Target page, context or browser has been closed");
            },
            answer: _ => Task.FromResult("never"),
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("never")));

        outcome.ShouldBe(new TabOutcome<string>.Closed("https://a.test/"));

        // The session's other tab lives on and still answers.
        (await manager.OnUrlAsync("s1", "https://b.test/", ctx.Object, StampPolicy.None, _ => Task.FromResult("alive")))
            .ShouldBeOfType<TabOutcome<string>.Ran>();
    }

    [Fact]
    public async Task ARefSupersededBetweenRoutingAndLocking_AnswersTheSupersededWall()
    {
        // The supersede half of the routing race: the ref routed while still active, and a
        // restamp finished while the call queued on the lock. Running anyway lands on the vague
        // not-found the walls exist to replace — the routing decision is re-asked under the lock.
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 2);

        // The holder itself restamps as its work's last breath, so its commit supersedes e-1
        // in the instant before the lock is released to the queued call.
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var holder = manager.OnCurrentTabAsync(
            "s1", StampPolicy.Restamp(RefNamespace.Element),
            async cx =>
            {
                entered.SetResult();
                await release.Task;
                await cx.StampAsync(_ => Task.FromResult(2));
                return true;
            });
        await entered.Task;

        var ran = false;
        var queued = manager.OnRefAsync("s1", "e-1", StampPolicy.None, _ =>
        {
            ran = true;
            return Task.FromResult(true);
        });
        await Eventually.Settle();
        release.SetResult();
        await holder;

        (await queued).ShouldBeOfType<TabOutcome<bool>.Superseded>().Url.ShouldBe("https://a.test/");
        ran.ShouldBeFalse();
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

    [Fact]
    public async Task ASecondStampInOneWork_IsRefusedByName_NotDeadlockedOnItsOwnLease()
    {
        // One work, one stamp: a second ask would wait on the very lock its first lease holds.
        // The seam refuses it by name instead of hanging the tab.
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            manager.BrowseAsync<bool>("s1", "https://a.test/", ctx.Object, async cx =>
            {
                await cx.StampAsync(_ => Task.FromResult(1));
                await cx.StampAsync(_ => Task.FromResult(1));
                return true;
            }));

        // The refused work's abandoned lease is still released; the next stamp proceeds.
        var next = await manager.BrowseAsync("s1", "https://a.test/", ctx.Object,
            async cx =>
            {
                await cx.StampAsync(_ => Task.FromResult(1));
                return true;
            });

        next.ShouldBeOfType<TabOutcome<bool>.Ran>();
    }

    [Fact]
    public async Task AStampAbandonedByAThrowingWork_DoesNotWedgeTheNextStamp()
    {
        // The lease's lock is released by the pipeline even when the work dies after opening it.
        var (ctx, _) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            manager.BrowseAsync<bool>("s1", "https://a.test/", ctx.Object, async cx =>
            {
                await cx.StampAsync(_ => Task.FromResult(1));
                throw new InvalidOperationException("work died");
            }));

        var next = await manager.BrowseAsync("s1", "https://a.test/", ctx.Object,
            async cx =>
            {
                await cx.StampAsync(_ => Task.FromResult(1));
                return true;
            });

        next.ShouldBeOfType<TabOutcome<bool>.Ran>();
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
            ranOn = cx.Page;
            return Task.FromResult(true);
        });

        personPages.ShouldHaveSingleItem();
        ranOn.ShouldBeSameAs(personPages[0].Mock.Object);

        // And the same context still reuses its own.
        await manager.BrowseAsync("s1", "https://a.test/", anonymous.Object, _ => Task.FromResult(true));
        anonymousPages.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task APopup_IsAdoptedIntoItsOpenersContext()
    {
        var (anonymous, _) = TabPoolFakes.CreateContext();
        var (person, personPages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", person.Object, _ => Task.FromResult(true));
        var popupPage = FakePage.Create("https://popup.test/window");
        personPages[0].RaisePopup(popupPage);
        await Eventually.Until(() => manager.Get("s1")!.Tabs.Count == 2, "the popup to join the pool");

        // The popup's address browsed in its opener's context reuses the popup's tab...
        IPage? personRan = null;
        await manager.BrowseAsync("s1", "https://popup.test/window", person.Object, cx =>
        {
            personRan = cx.Page;
            return Task.FromResult(true);
        });
        personRan.ShouldBeSameAs(popupPage.Mock.Object);

        // ...and in another context opens a tab of its own.
        IPage? anonymousRan = null;
        await manager.BrowseAsync("s1", "https://popup.test/window", anonymous.Object, cx =>
        {
            anonymousRan = cx.Page;
            return Task.FromResult(true);
        });
        anonymousRan.ShouldNotBeSameAs(popupPage.Mock.Object);
    }

    // ---- The work deadline ---------------------------------------------------------------------
    // A page whose script holds its thread answers no call made on it, and page.content() has no
    // timeout of its own: on 2026-11-27 one browse of a torrent index waited on it for good,
    // holding its tab's lock and the turn that asked.

    private static readonly TimeSpan _workDeadline = TimeSpan.FromMinutes(3);

    private static (BrowserSessionManager Manager, FakeTimeProvider Time) DeadlineManager()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        return (new BrowserSessionManager(time, workDeadline: _workDeadline), time);
    }

    // A work that never finishes, and the moment it started.
    private static (Func<TabWorkContext, Task<T>> Work, Task Entered) Wedged<T>(
        Func<TabWorkContext, Task>? before = null)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (async cx =>
        {
            entered.TrySetResult();
            if (before is not null)
            {
                await before(cx);
            }

            await new TaskCompletionSource<T>().Task;
            return default!;
        }, entered.Task);
    }

    [Fact]
    public async Task AWorkThatNeverFinishes_ClosesItsTabAtTheDeadline_AndAnswersTheUnresponsiveWall()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        var (manager, time) = DeadlineManager();
        await using var owned = manager;
        var (work, entered) = Wedged<bool>();

        var browse = manager.BrowseAsync("s1", "https://a.test/", ctx.Object, work);
        await entered;

        time.Advance(_workDeadline - TimeSpan.FromSeconds(1));
        browse.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        (await browse.WaitAsync(TimeSpan.FromSeconds(10)))
            .ShouldBeOfType<TabOutcome<bool>.Unresponsive>().Url.ShouldBe("https://a.test/");
        pages[0].Closed.ShouldBeTrue();
    }

    [Fact]
    public async Task AfterAWedgedBrowse_TheSameUrlBrowsesAgain()
    {
        var (ctx, _) = TabPoolFakes.CreateContext();
        var (manager, time) = DeadlineManager();
        await using var owned = manager;
        var (work, entered) = Wedged<string>();

        var wedged = manager.BrowseAsync("s1", "https://a.test/", ctx.Object, work);
        await entered;
        time.Advance(_workDeadline);
        await wedged.WaitAsync(TimeSpan.FromSeconds(10));

        var again = await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult("second"))
            .WaitAsync(TimeSpan.FromSeconds(10));

        again.ShouldBeOfType<TabOutcome<string>.Ran>().Result.ShouldBe("second");
    }

    [Fact]
    public async Task AWorkWedgedInsideItsStamp_LeavesTheSessionsNumbersToOthers()
    {
        // The stamp lease is session-wide: a work stuck in its stamping script would otherwise
        // stall every later stamp of every tab in the session.
        var (ctx, _) = TabPoolFakes.CreateContext();
        var (manager, time) = DeadlineManager();
        await using var owned = manager;
        var (work, entered) = Wedged<bool>(cx => cx.StampAsync(_ => new TaskCompletionSource<int>().Task));

        var wedged = manager.BrowseAsync("s1", "https://a.test/", ctx.Object, work);
        await entered;
        time.Advance(_workDeadline);
        await wedged.WaitAsync(TimeSpan.FromSeconds(10));

        var other = await manager.BrowseAsync("s1", "https://b.test/", ctx.Object, async cx =>
        {
            await cx.StampAsync(_ => Task.FromResult(2));
            return true;
        }).WaitAsync(TimeSpan.FromSeconds(10));

        other.ShouldBeOfType<TabOutcome<bool>.Ran>();
    }

    [Fact]
    public async Task AnAbandonedWorkThatStampsLate_IsRefusedTheSessionsNumbers()
    {
        // A work the deadline gave up on can still wake — its page's close ends Playwright's
        // calls — and a stamp asked then would take the session's numbers with nobody left to
        // release them.
        var (ctx, _) = TabPoolFakes.CreateContext();
        var (manager, time) = DeadlineManager();
        await using var owned = manager;
        var resume = new TaskCompletionSource();
        var lateStamp = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var wedged = manager.BrowseAsync("s1", "https://a.test/", ctx.Object, async cx =>
        {
            entered.SetResult();
            await resume.Task;
            try
            {
                await cx.StampAsync(_ => Task.FromResult(1));
                lateStamp.SetResult(null);
            }
            catch (Exception ex)
            {
                lateStamp.SetResult(ex);
            }

            return true;
        });
        await entered.Task;
        time.Advance(_workDeadline);
        await wedged.WaitAsync(TimeSpan.FromSeconds(10));
        resume.SetResult();

        (await lateStamp.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeOfType<InvalidOperationException>();
        var other = await manager.BrowseAsync("s1", "https://b.test/", ctx.Object, async cx =>
        {
            await cx.StampAsync(_ => Task.FromResult(2));
            return true;
        }).WaitAsync(TimeSpan.FromSeconds(10));
        other.ShouldBeOfType<TabOutcome<bool>.Ran>();
    }

    [Fact]
    public async Task AnActionThatNeverFinishes_AnswersTheUnresponsiveWall()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        var (manager, time) = DeadlineManager();
        await using var owned = manager;
        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 3);
        var (act, entered) = Wedged<string?>();

        var action = manager.OnRefAsync(
            "s1", "e-1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            act,
            answer: _ => Task.FromResult("acted"),
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("popup")));
        await entered;
        time.Advance(_workDeadline);

        (await action.WaitAsync(TimeSpan.FromSeconds(10)))
            .ShouldBeOfType<TabOutcome<string>.Unresponsive>().Url.ShouldBe("https://a.test/");
        pages[0].Closed.ShouldBeTrue();
    }

    [Fact]
    public async Task AWorkThatFindsItsPageUnresponsive_ClosesTheTab_AndTheSameUrlBrowsesAgain()
    {
        // A page read that outran its own short bound says the page has stopped answering; the
        // tab is closed then, not at the deadline, so the wedge costs seconds rather than minutes.
        var (ctx, pages) = TabPoolFakes.CreateContext();
        var (manager, _) = DeadlineManager();
        await using var owned = manager;

        var outcome = await manager.BrowseAsync<bool>("s1", "https://a.test/", ctx.Object,
            _ => throw new PageUnresponsiveException("https://a.test/"));

        outcome.ShouldBeOfType<TabOutcome<bool>.Unresponsive>().Url.ShouldBe("https://a.test/");
        pages[0].Closed.ShouldBeTrue();
        (await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult("again")))
            .ShouldBeOfType<TabOutcome<string>.Ran>().Result.ShouldBe("again");
    }

    [Fact]
    public async Task AWedgedWorkWhoseCallIsCancelled_ClosesItsTabThen_AndTheSameUrlBrowsesAgain()
    {
        // A person's stop reaches the server as the call's token, which Playwright's reads never
        // look at: closing the page is what actually stops a page's work, so a stop is not left
        // holding the tab until the deadline. No clock moves here — the cancel alone ends it.
        var (ctx, pages) = TabPoolFakes.CreateContext();
        var (manager, _) = DeadlineManager();
        await using var owned = manager;
        var (work, entered) = Wedged<bool>();
        using var stop = new CancellationTokenSource();

        var browse = manager.BrowseAsync("s1", "https://a.test/", ctx.Object, work, stop.Token);
        await entered;
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(browse.WaitAsync(TimeSpan.FromSeconds(10)));
        pages[0].Closed.ShouldBeTrue();
        (await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult("again"))
                .WaitAsync(TimeSpan.FromSeconds(10)))
            .ShouldBeOfType<TabOutcome<string>.Ran>().Result.ShouldBe("again");
    }
}