using Infrastructure.Clients.Browser;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class PageReadsTests
{
    [Fact]
    public async Task APageThatDoesNotAnswerWithinTheBound_IsUnresponsive()
    {
        // page.content() has no timeout of its own: a page whose script holds its thread kept one
        // browse waiting on it for 35 minutes.
        var time = new FakeTimeProvider();
        var page = new Mock<IPage>();
        page.SetupGet(p => p.Url).Returns("https://hung.test/");
        page.Setup(p => p.ContentAsync()).Returns(new TaskCompletionSource<string>().Task);

        var read = PageReads.ContentAsync(page.Object, time);
        time.Advance(PageReads.Deadline - TimeSpan.FromSeconds(1));
        read.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        (await Should.ThrowAsync<PageUnresponsiveException>(read.WaitAsync(TimeSpan.FromSeconds(10))))
            .Url.ShouldBe("https://hung.test/");
    }

    // Firefox answers a resize only once its window has resized, and has no bound of its own either:
    // beside a second suite one resize of a login view was never answered, and the call that sent it
    // waited until the run was killed. The view is drawn at the size it has.
    [Fact]
    public async Task AResizeThatIsNeverAnswered_IsGivenUpOnceTheBoundIsSpent()
    {
        var time = new FakeTimeProvider();
        var page = new Mock<IPage>();
        page.Setup(p => p.SetViewportSizeAsync(390, 700)).Returns(new TaskCompletionSource().Task);

        var resize = PageReads.ResizeAsync(page.Object, 390, 700, time);
        time.Advance(PageReads.ResizeDeadline - TimeSpan.FromSeconds(1));
        resize.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        (await resize.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeFalse();
    }

    // The page takes its size and the answer is lost, now and then: a person's view stood still for the
    // whole bound, at the size it had been asked for from the first half second.
    [Fact]
    public async Task AResizeWhoseAnswerIsLost_IsDoneOnceThePageHasTheSize()
    {
        var time = new FakeTimeProvider();
        var page = new Mock<IPage>();
        page.Setup(p => p.SetViewportSizeAsync(390, 700)).Returns(new TaskCompletionSource().Task);
        page.SetupSequence(p => p.EvaluateAsync<int[]>(It.IsAny<string>(), null))
            .ReturnsAsync([1280, 720])
            .ThrowsAsync(new PlaywrightException("Execution context was destroyed, most likely because of a navigation"))
            .ReturnsAsync([390, 700]);

        var resize = PageReads.ResizeAsync(page.Object, 390, 700, time);
        var began = time.GetTimestamp();
        while (!resize.IsCompleted && time.GetElapsedTime(began) < PageReads.ResizeDeadline / 2)
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(1);
        }

        resize.IsCompleted.ShouldBeTrue("it waited on for an answer that never comes");
        (await resize).ShouldBeTrue();
    }

    [Fact]
    public async Task AResizeThatIsAnswered_SaysSo()
    {
        var page = new Mock<IPage>();
        page.Setup(p => p.SetViewportSizeAsync(390, 700)).Returns(Task.CompletedTask);

        (await PageReads.ResizeAsync(page.Object, 390, 700, TimeProvider.System)).ShouldBeTrue();
    }

    // A page that sends itself on as it loads (a bot check's `location.replace`) is between documents for a
    // moment, and a read that falls there is refused by the browser, not answered: once in a loaded run that
    // refusal was the browse's error. The read is made again of the document that follows.
    [Fact]
    public async Task ARead_RefusedBecauseThePageIsNavigating_IsMadeAgainOfTheDocumentThatFollows()
    {
        var page = new Mock<IPage>();
        page.SetupGet(p => p.Url).Returns("https://challenge.test/thread");
        page.SetupSequence(p => p.ContentAsync())
            .ThrowsAsync(new PlaywrightException("Unable to retrieve content because the page is navigating and changing the content."))
            .ReturnsAsync("<html>the thread</html>");

        (await PageReads.ContentAsync(page.Object, TimeProvider.System)).ShouldBe("<html>the thread</html>");
    }

    // One that never stops navigating is not waited on for ever: the refusal is the read's own once the
    // bound is spent.
    [Fact]
    public async Task APageThatNeverStopsNavigating_RefusesTheReadOnceTheBoundIsSpent()
    {
        var time = new FakeTimeProvider();
        var page = new Mock<IPage>();
        page.SetupGet(p => p.Url).Returns("https://spinning.test/");
        page.Setup(p => p.ContentAsync()).Returns(() =>
        {
            time.Advance(TimeSpan.FromSeconds(20));
            return Task.FromException<string>(
                new PlaywrightException("Unable to retrieve content because the page is navigating and changing the content."));
        });

        await Should.ThrowAsync<PlaywrightException>(PageReads.ContentAsync(page.Object, time).WaitAsync(TimeSpan.FromSeconds(10)));
        page.Verify(p => p.ContentAsync(), Times.AtMost(4));
    }
}