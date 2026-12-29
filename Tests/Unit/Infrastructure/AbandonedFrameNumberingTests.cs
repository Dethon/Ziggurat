using System.Text.Json;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// A frame whose script is not waited for may still run, and stamp, after the capture has gone on. The
// numbers it was offered were handed to the next frame as well, so one ref named two elements.
public class AbandonedFrameNumberingTests
{
    [Fact]
    public async Task AFrameGivenUpOn_KeepsTheNumbersItWasOffered_AndTheNextFrameDrawsPastThem()
    {
        var startsOffered = new List<int>();
        var page = new Mock<IPage>();
        page.Setup(p => p.MainFrame.EvaluateAsync<string>(It.IsAny<string>(), It.IsAny<object>()))
            .ReturnsAsync(Answer(
                [new(0, "button", "Outside") { Ref = 1 }, new(0, "iframe", "Slow"), new(0, "iframe", "Quick")], frames: [1, 2]));
        page.Setup(p => p.MainFrame.Locator(It.Is<string>(s => s.EndsWith(":0']")), It.IsAny<FrameLocatorOptions>()))
            .Returns(FrameAt(startsOffered, new TaskCompletionSource<string>().Task));
        page.Setup(p => p.MainFrame.Locator(It.Is<string>(s => s.EndsWith(":1']")), It.IsAny<FrameLocatorOptions>()))
            .Returns(FrameAt(startsOffered, Task.FromResult(Answer([new(0, "button", "Reserve") { Ref = 502 }]))));
        var service = new AccessibilitySnapshotService(frameDeadline: TimeSpan.FromMilliseconds(50));

        var captured = await service.CaptureAsync(new BoundedPage(page.Object, TimeProvider.System), startNumber: 1, augmentRefs: true);

        startsOffered.ShouldBe([2, 2 + AccessibilitySnapshotService.MaxFrameRefs]);
        captured.Stamped.ShouldBe(1 + AccessibilitySnapshotService.MaxFrameRefs + 1);
        captured.Snapshot.Text.ShouldBe(
            """
            - button "Outside" [ref=e-1]
            - iframe "Slow"
            - iframe "Quick"
              - button "Reserve" [ref=e-502]
            """);
        captured.Snapshot.Nodes.Where(node => node.Unread).ShouldHaveSingleItem().Name.ShouldBe("Slow");
    }

    // Read around a ref, a frame is what the capture began in: it draws numbers without a limit, so none could be
    // counted as its own, and the page cannot be numbered past them.
    [Fact]
    public async Task AFrameReadAroundARef_ThatNeverAnswers_TakesItsPageWithIt()
    {
        var clock = new ArmedClock();
        var page = new Mock<IPage>();
        var main = new Mock<IFrame>();
        var frame = new Mock<IFrame>();
        page.SetupGet(p => p.Url).Returns("https://hung.test/");
        page.SetupGet(p => p.MainFrame).Returns(main.Object);
        page.SetupGet(p => p.Frames).Returns([main.Object, frame.Object]);
        main.Setup(f => f.Locator("[data-ref='e-7']", null)).Returns(Mock.Of<ILocator>(l => l.CountAsync() == Task.FromResult(0)));
        frame.Setup(f => f.Locator("[data-ref='e-7']", null)).Returns(Mock.Of<ILocator>(l => l.CountAsync() == Task.FromResult(1)));
        frame.SetupGet(f => f.ParentFrame).Returns(main.Object);
        frame.Setup(f => f.FrameElementAsync()).ReturnsAsync(Mock.Of<IElementHandle>());
        frame.Setup(f => f.EvaluateAsync<string>(It.IsAny<string>(), It.IsAny<object>()))
            .Returns(new TaskCompletionSource<string>().Task);

        var reading = new AccessibilitySnapshotService().CaptureAsync(new BoundedPage(page.Object, clock), near: "e-7");
        await clock.AdvancePastAsync(BoundedPage.Deadline);

        await Should.ThrowAsync<PageUnresponsiveException>(reading.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private static ILocator FrameAt(List<int> startsOffered, Task<string> answer)
    {
        var frame = new Mock<IFrame>();
        frame.Setup(f => f.EvaluateAsync<string>(It.IsAny<string>(), It.IsAny<object>()))
            .Returns((string _, object args) =>
            {
                var said = JsonSerializer.SerializeToElement(args);
                said.GetProperty("maxStamps").GetInt32().ShouldBe(AccessibilitySnapshotService.MaxFrameRefs);
                startsOffered.Add(said.GetProperty("startNumber").GetInt32());
                return answer;
            });
        var element = new Mock<IElementHandle>();
        element.Setup(e => e.ContentFrameAsync()).ReturnsAsync(frame.Object);
        var locator = new Mock<ILocator>();
        locator.Setup(l => l.ElementHandleAsync(It.IsAny<LocatorElementHandleOptions>())).ReturnsAsync(element.Object);
        return locator.Object;
    }

    // As the script answers, one number drawn.
    private static string Answer(IReadOnlyList<SnapshotNode> nodes, IReadOnlyList<int>? frames = null) =>
        JsonSerializer.Serialize(new { nodes, frames = frames ?? [], stamped = 1 }, JsonSerializerOptions.Web);
}