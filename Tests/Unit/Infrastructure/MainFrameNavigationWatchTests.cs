using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// Whether the page has sent itself somewhere it has not arrived yet. Firefox reports a navigation's
// request from its parent process and a commit from the page's own, so under load the commit of the
// document already on screen can be reported after the request its script made next: a busy suite
// read the bot check itself ("One moment.") because that late commit cleared the follow-up still in
// flight.
public sealed class MainFrameNavigationWatchTests
{
    private readonly Mock<IPage> _page = new();
    private readonly Mock<IFrame> _mainFrame = new();

    private IRequest Navigation(string url)
    {
        var request = new Mock<IRequest>();
        request.SetupGet(r => r.IsNavigationRequest).Returns(true);
        request.SetupGet(r => r.Frame).Returns(_mainFrame.Object);
        request.SetupGet(r => r.Url).Returns(url);
        return request.Object;
    }

    private void Requested(string url) => _page.Raise(p => p.Request += null, _page.Object, Navigation(url));

    private void Committed(string url)
    {
        _mainFrame.SetupGet(f => f.Url).Returns(url);
        _page.Raise(p => p.FrameNavigated += null, _page.Object, _mainFrame.Object);
    }

    [Fact]
    public void TheEarlierDocumentsCommit_ReportedAfterTheNextRequest_LeavesTheNextOneInFlight()
    {
        using var watch = new MainFrameNavigationWatch(new BoundedPage(_page.Object, TimeProvider.System));

        Requested("https://site.test/thread?solution=1");
        Committed("https://site.test/thread");

        watch.InFlight.ShouldBeTrue();
    }

    // A redirect is a request of its own for every hop, and the page commits the last.
    [Fact]
    public void ARedirectedNavigation_EndsAtTheLastHopsCommit()
    {
        using var watch = new MainFrameNavigationWatch(new BoundedPage(_page.Object, TimeProvider.System));

        Requested("https://site.test/login");
        Requested("https://site.test/home");
        Committed("https://site.test/home#top");

        watch.InFlight.ShouldBeFalse();
    }

    [Fact]
    public async Task WaitAsync_AnswersOnceTheRequestedDocumentCommits()
    {
        using var watch = new MainFrameNavigationWatch(new BoundedPage(_page.Object, TimeProvider.System));
        Requested("https://site.test/thread?solution=1");

        var waiting = watch.WaitAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        Committed("https://site.test/thread");
        waiting.IsCompleted.ShouldBeFalse();
        Committed("https://site.test/thread?solution=1");

        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // Firefox stops parsing a page whose script navigates and issues the request only later, so for
    // a moment the page is complete, says it is leaving, and nothing is in flight. Told so, the watch
    // waits for the next commit as it waits for a request's.
    [Fact]
    public async Task APageThatSaysItIsLeaving_IsInFlightUntilTheNextCommit()
    {
        using var watch = new MainFrameNavigationWatch(new BoundedPage(_page.Object, TimeProvider.System));

        SaysItIsLeaving();
        (await watch.IsLeavingAsync()).ShouldBeTrue();
        watch.InFlight.ShouldBeTrue();
        var waiting = watch.WaitAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        Requested("https://site.test/thread?solution=1");
        Committed("https://site.test/thread?solution=1");

        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        watch.InFlight.ShouldBeFalse();
    }

    private void SaysItIsLeaving() =>
        _page.Setup(p => p.MainFrame.EvaluateAsync<bool>(It.IsAny<string>(), It.IsAny<object?>())).ReturnsAsync(true);

    [Fact]
    public async Task AnExpectedCommitWithNoRequestSeen_StillEndsTheFlight()
    {
        using var watch = new MainFrameNavigationWatch(new BoundedPage(_page.Object, TimeProvider.System));

        SaysItIsLeaving();
        (await watch.IsLeavingAsync()).ShouldBeTrue();
        var waiting = watch.WaitAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        Committed("https://site.test/elsewhere");

        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        watch.InFlight.ShouldBeFalse();
    }

    // A watch begun on a page already under way (a window, once its click is done) may read that the page is
    // leaving as it leaves: the commit it would then wait for has been.
    [Fact]
    public async Task APageThatLeftWhileItWasBeingAsked_IsThereAlready()
    {
        using var watch = new MainFrameNavigationWatch(new BoundedPage(_page.Object, TimeProvider.System));
        _page.Setup(p => p.MainFrame.EvaluateAsync<bool>(It.IsAny<string>(), It.IsAny<object?>())).ReturnsAsync(() =>
        {
            Committed("https://site.test/bank");
            return true;
        });

        (await watch.IsLeavingAsync()).ShouldBeTrue();

        watch.InFlight.ShouldBeFalse();
    }
}