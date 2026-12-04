using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public partial class TabProtocolTests
{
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
}