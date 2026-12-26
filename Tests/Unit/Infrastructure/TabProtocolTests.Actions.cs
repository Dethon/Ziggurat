using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public partial class TabProtocolTests
{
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
                answeredFrom = cx.Page.Playwright;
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
        (await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.Page.Playwright)))
            .ShouldBeOfType<TabOutcome<IPage>.Ran>().Result.ShouldBeSameAs(popupPage.Mock.Object);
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
}