using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public partial class TabProtocolTests
{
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
        // The session is alive; only the tab died, so the wall names the page to browse again.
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
}