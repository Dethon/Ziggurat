using System.Text.Json;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class BoundedPageTests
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

        var read = new BoundedPage(page.Object, time).ContentAsync();
        time.Advance(BoundedPage.Deadline - TimeSpan.FromSeconds(1));
        read.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        (await Should.ThrowAsync<PageUnresponsiveException>(read.WaitAsync(TimeSpan.FromSeconds(10))))
            .Url.ShouldBe("https://hung.test/");
    }

    [Fact]
    public async Task AQuestionThePagesOwnDocumentNeverAnswers_IsThePageBeingUnresponsive()
    {
        var clock = new ArmedClock();
        var page = new Mock<IPage>();
        page.SetupGet(p => p.Url).Returns("https://hung.test/");
        page.Setup(p => p.MainFrame.EvaluateAsync<string>("() => document.title", null)).Returns(Never<string>());

        var asked = new BoundedPage(page.Object, clock).EvaluateAsync<string>("() => document.title");
        await clock.AdvancePastAsync(BoundedPage.Deadline);

        (await Should.ThrowAsync<PageUnresponsiveException>(asked.WaitAsync(TimeSpan.FromSeconds(10))))
            .Url.ShouldBe("https://hung.test/");
    }

    // A click, a key and the wheel are taken by the page's own thread: one that hangs in what they set off never
    // says it has them.
    [Fact]
    public async Task AGestureThePageNeverTakes_IsThePageBeingUnresponsive()
    {
        var clock = new ArmedClock();
        var page = new Mock<IPage>();
        page.SetupGet(p => p.MainFrame).Returns(Mock.Of<IFrame>());
        page.Setup(p => p.Mouse.ClickAsync(10, 20, null)).Returns(Never<bool>());

        var clicked = new BoundedPage(page.Object, clock).MouseAsync(mouse => mouse.ClickAsync(10, 20));
        await clock.AdvancePastAsync(BoundedPage.Deadline);

        await Should.ThrowAsync<PageUnresponsiveException>(clicked.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // The page around it still answers: a frame that does not is passed over, sooner, and closes no tab.
    [Fact]
    public async Task AQuestionAFrameNeverAnswers_IsThatFramesAlone()
    {
        var clock = new ArmedClock();
        var (page, frames) = PageOf(1);
        frames[0].Setup(f => f.EvaluateAsync<int>("() => 1", null)).Returns(Never<int>());
        var frame = new BoundedPage(page.Object, clock).Frames.Single();

        var asked = frame.EvaluateAsync<int>("() => 1");
        var passedOver = frame.EvaluateAsync<int>("() => 1").IfBetweenDocumentsAsync(-1);
        await clock.AdvancePastAsync(BoundedFrame.Deadline, previously: 1);

        await Should.ThrowAsync<TimeoutException>(asked.WaitAsync(TimeSpan.FromSeconds(10)));
        (await passedOver.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(-1);
        BoundedFrame.Deadline.ShouldBeLessThan(BoundedPage.Deadline);
    }

    // Playwright ends some of its waits by itself, on a page that is alive: the bound was not spent.
    [Fact]
    public async Task AQuestionThatEndedByItself_IsNoUnresponsivePage()
    {
        var page = new Mock<IPage>();
        var button = new Mock<ILocator>();
        button.Setup(b => b.BoundingBoxAsync(null)).ThrowsAsync(new TimeoutException("Timeout 15000ms exceeded."));
        page.SetupGet(p => p.MainFrame).Returns(Mock.Of<IFrame>());

        await Should.ThrowAsync<TimeoutException>(new BoundedPage(page.Object, TimeProvider.System).Main.BoxAsync(button.Object));
    }

    [Fact]
    public async Task APageBetweenTwoDocuments_GivesWhatStandsForAnAnswer()
    {
        (await Task.FromException<string>(
                new PlaywrightException("Execution context was destroyed, most likely because of a navigation"))
            .IfBetweenDocumentsAsync("instead")).ShouldBe("instead");
        (await Task.FromResult("the answer").IfBetweenDocumentsAsync("instead")).ShouldBe("the answer");
    }

    // What the tab protocol tells apart: neither is a page that will answer in a moment.
    [Fact]
    public async Task APageThatIsClosed_OrStoppedAnswering_IsNotBetweenTwoDocuments()
    {
        await Should.ThrowAsync<PlaywrightException>(Task.FromException<string>(
            new PlaywrightException("Target page, context or browser has been closed")).IfBetweenDocumentsAsync("instead"));
        await Should.ThrowAsync<PageUnresponsiveException>(Task.FromException<string>(
            new PageUnresponsiveException("https://hung.test/")).IfBetweenDocumentsAsync("instead"));
    }

    [Fact]
    public async Task ARefInAFrame_IsFoundThere_ThoughTheFrameBeforeItNeverAnswers()
    {
        var clock = new ArmedClock();
        var (page, frames) = PageOf(2);
        page.Setup(p => p.MainFrame.Locator("[data-ref='e-7']", null)).Returns(Holding(Task.FromResult(0)));
        frames[0].Setup(f => f.Locator("[data-ref='e-7']", null)).Returns(Holding(Never<int>()));
        frames[1].Setup(f => f.Locator("[data-ref='e-7']", null)).Returns(Holding(Task.FromResult(1)));

        var target = await AccessibilitySnapshotService.FindRefAsync(new BoundedPage(page.Object, clock), "e-7")
            .WaitAsync(TimeSpan.FromSeconds(10));

        target.Locator.ShouldBeSameAs(frames[1].Object.Locator("[data-ref='e-7']"));
    }

    // Nowhere else to be, so the page's own locator is what says it is gone, once the silent frame is given up on.
    [Fact]
    public async Task ARefThatIsNowhere_IsThePagesOwnToMiss_OnceASilentFrameIsGivenUpOn()
    {
        var clock = new ArmedClock();
        var (page, frames) = PageOf(1);
        page.Setup(p => p.MainFrame.Locator("[data-ref='e-7']", null)).Returns(Holding(Task.FromResult(0)));
        frames[0].Setup(f => f.Locator("[data-ref='e-7']", null)).Returns(Holding(Never<int>()));

        var finding = AccessibilitySnapshotService.FindRefAsync(new BoundedPage(page.Object, clock), "e-7");
        await clock.AdvancePastAsync(BoundedFrame.Deadline);

        (await finding.WaitAsync(TimeSpan.FromSeconds(10))).Frame.IsMain.ShouldBeTrue();
    }

    // Every step of it passes over a control it cannot read, and a page that stopped answering reads like one.
    [Fact]
    public async Task ClosingOverlays_OnAPageThatStoppedAnswering_SaysSo()
    {
        var page = new Mock<IPage>();
        page.SetupGet(p => p.Url).Returns("https://hung.test/");
        page.Setup(p => p.MainFrame.EvaluateAsync<bool[]>(It.IsAny<string>(), It.IsAny<object?>()))
            .ReturnsAsync((string _, object args) => [.. ((string[])((object[])args)[0]).Select(_ => true)]);
        page.Setup(p => p.MainFrame.EvaluateAsync<JsonElement?>(It.IsAny<string>(), It.IsAny<object?>()))
            .ThrowsAsync(new PageUnresponsiveException("https://hung.test/"));

        await Should.ThrowAsync<PageUnresponsiveException>(new ModalDismisser().DismissAsync(
            new BoundedPage(page.Object, TimeProvider.System), JudgmentCaller.None, CancellationToken.None));
    }

    private static Task<T> Never<T>() => new TaskCompletionSource<T>().Task;

    private static ILocator Holding(Task<int> count) => Mock.Of<ILocator>(locator => locator.CountAsync() == count);

    private static (Mock<IPage> Page, IReadOnlyList<Mock<IFrame>> Frames) PageOf(int frames)
    {
        var page = new Mock<IPage>();
        var main = new Mock<IFrame>();
        var inside = Enumerable.Range(0, frames).Select(_ => new Mock<IFrame>()).ToList();
        page.SetupGet(p => p.MainFrame).Returns(main.Object);
        page.SetupGet(p => p.Frames).Returns([main.Object, .. inside.Select(frame => frame.Object)]);
        return (page, inside);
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
        page.SetupGet(p => p.MainFrame).Returns(Mock.Of<IFrame>());

        var resize = new BoundedPage(page.Object, time).ResizeAsync(390, 700);
        time.Advance(BoundedPage.ResizeDeadline - TimeSpan.FromSeconds(1));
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
        page.SetupSequence(p => p.MainFrame.EvaluateAsync<int[]>(It.IsAny<string>(), null))
            .ReturnsAsync([1280, 720])
            .ThrowsAsync(new PlaywrightException("Execution context was destroyed, most likely because of a navigation"))
            .ReturnsAsync([390, 700]);

        var resize = new BoundedPage(page.Object, time).ResizeAsync(390, 700);
        var began = time.GetTimestamp();
        while (!resize.IsCompleted && time.GetElapsedTime(began) < BoundedPage.ResizeDeadline / 2)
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
        page.SetupGet(p => p.MainFrame).Returns(Mock.Of<IFrame>());

        (await new BoundedPage(page.Object, TimeProvider.System).ResizeAsync(390, 700)).ShouldBeTrue();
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

        (await new BoundedPage(page.Object, TimeProvider.System).ContentAsync()).ShouldBe("<html>the thread</html>");
    }

    // A script that reads it is refused in other words.
    [Fact]
    public async Task AScriptsRead_RefusedBecauseThePageIsNavigating_IsMadeAgainOfTheDocumentThatFollows()
    {
        var frame = new Mock<IFrame>();
        frame.SetupSequence(f => f.EvaluateAsync<string>("() => read()", null))
            .ThrowsAsync(new PlaywrightException("Execution context was destroyed, most likely because of a navigation"))
            .ReturnsAsync("<html>the thread</html>");
        var page = new Mock<IPage>();
        page.SetupGet(p => p.Url).Returns("https://challenge.test/thread");
        page.SetupGet(p => p.MainFrame).Returns(frame.Object);

        (await new BoundedPage(page.Object, TimeProvider.System).ReadAsync("() => read()")).ShouldBe("<html>the thread</html>");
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

        await Should.ThrowAsync<PlaywrightException>(new BoundedPage(page.Object, time).ContentAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        page.Verify(p => p.ContentAsync(), Times.AtMost(4));
    }

    // The next document can take the whole bound to come, and none of it was left for the read then: the browse
    // ended in a refusal of the bound itself, an argument out of range.
    [Fact]
    public async Task APageWhoseNextDocumentNeverComes_RefusesTheRead()
    {
        var time = new FakeTimeProvider();
        var page = new Mock<IPage>();
        page.SetupGet(p => p.Url).Returns("https://leaving.test/");
        page.Setup(p => p.ContentAsync()).ThrowsAsync(
            new PlaywrightException("Unable to retrieve content because the page is navigating and changing the content."));
        page.Setup(p => p.WaitForLoadStateAsync(LoadState.DOMContentLoaded, It.IsAny<PageWaitForLoadStateOptions>()))
            .Returns((LoadState? _, PageWaitForLoadStateOptions options) =>
            {
                time.Advance(TimeSpan.FromMilliseconds(options.Timeout!.Value + 5));
                return Task.FromException(new TimeoutException("Timeout exceeded."));
            });

        (await Should.ThrowAsync<PlaywrightException>(new BoundedPage(page.Object, time).ContentAsync().WaitAsync(TimeSpan.FromSeconds(10))))
            .Message.ShouldContain("is navigating");
    }
}