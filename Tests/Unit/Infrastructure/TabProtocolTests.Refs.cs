using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public partial class TabProtocolTests
{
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
        // Routing found a live tab, and the eviction landed before the lock: the under-lock re-check answers
        // the closed wall, never a crash or a wrong page.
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

    [Fact]
    public async Task ARefSupersededBetweenRoutingAndLocking_AnswersTheSupersededWall()
    {
        // The supersede half of the routing race: the ref routed while active, and a restamp finished while
        // the call queued. Running anyway would land on the vague not-found the walls exist to replace.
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
}