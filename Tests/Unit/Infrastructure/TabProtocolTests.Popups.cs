using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public partial class TabProtocolTests
{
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
            "s1", StampPolicy.None, cx => Task.FromResult(cx.Page.Playwright));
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

        (await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.Page.Playwright)))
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
        var queued = manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.Page.Playwright));
        await Eventually.Settle();

        pages[0].RaisePopup(popup);
        release.SetResult();
        await holder;

        (await queued).ShouldBe(new TabOutcome<IPage>.Ran(popup.Mock.Object));
        (await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.Page.Playwright)))
            .ShouldBe(new TabOutcome<IPage>.Ran(popup.Mock.Object));
    }

    [Fact]
    public async Task AStalePendingPopupFromAnEarlierCall_DoesNotDivertTheAction()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();

        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await StampElementsAsync(manager, "s1", 1);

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

    // A click at a point names no ref, and opens windows all the same: it was answered from the page behind.
    [Theory]
    [InlineData(true, "from the popup")]
    [InlineData(false, "from the acting tab")]
    public async Task AnActOnTheCurrentTab_AnswersFromThePopupItOpened_AndFromNoneLeftOver(bool opensOne, string answered)
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        if (!opensOne)
        {
            // Opened by an earlier call, and its opener looked at again since, which makes it current.
            pages[0].RaisePopup(FakePage.Create("https://popup.test/earlier"));
            await manager.OnUrlAsync("s1", "https://a.test/", ctx.Object, StampPolicy.None, _ => Task.FromResult(true));
        }

        var outcome = await manager.OnCurrentTabAsync(
            "s1", StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            ActThat(_ =>
            {
                if (opensOne)
                {
                    pages[0].RaisePopup(FakePage.Create("https://popup.test/window"));
                }

                return Task.CompletedTask;
            }),
            answer: _ => Task.FromResult("from the acting tab"),
            popup: new PopupAnswer<string>(
                StampPolicy.Restamp(RefNamespace.Element), _ => Task.FromResult("from the popup")));

        var ran = outcome.ShouldBeOfType<TabOutcome<string>.Ran>();
        (ran.Result, ran.PopupAnswered).ShouldBe((answered, opensOne));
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
            personRan = cx.Page.Playwright;
            return Task.FromResult(true);
        });
        personRan.ShouldBeSameAs(popupPage.Mock.Object);

        // ...and in another context opens a tab of its own.
        IPage? anonymousRan = null;
        await manager.BrowseAsync("s1", "https://popup.test/window", anonymous.Object, cx =>
        {
            anonymousRan = cx.Page.Playwright;
            return Task.FromResult(true);
        });
        anonymousRan.ShouldNotBeSameAs(popupPage.Mock.Object);
    }
}