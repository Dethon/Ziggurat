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
        page.Setup(p => p.MainFrame.EvaluateAsync<JsonElement>(It.IsAny<string>(), It.IsAny<object>()))
            .ReturnsAsync((string _, object args) =>
            {
                var token = JsonSerializer.SerializeToElement(args).GetProperty("slotToken").GetString();
                return Answer(
                    $"- button \"Outside\" [ref=e-1]\n- iframe \"Slow\" \u27e6frame:{token}:0\u27e7\n- iframe \"Quick\" \u27e6frame:{token}:1\u27e7",
                    stamped: 1);
            });
        page.Setup(p => p.MainFrame.Locator(It.Is<string>(s => s.EndsWith(":0']")), It.IsAny<FrameLocatorOptions>()))
            .Returns(FrameAt(startsOffered, new TaskCompletionSource<JsonElement>().Task));
        page.Setup(p => p.MainFrame.Locator(It.Is<string>(s => s.EndsWith(":1']")), It.IsAny<FrameLocatorOptions>()))
            .Returns(FrameAt(startsOffered, Task.FromResult(Answer("- button \"Reserve\" [ref=e-502]", stamped: 1))));
        var service = new AccessibilitySnapshotService(frameDeadline: TimeSpan.FromMilliseconds(50));

        var captured = await service.CaptureAsync(new BoundedPage(page.Object, TimeProvider.System), null, "s", startNumber: 1, augmentRefs: true);

        startsOffered.ShouldBe([2, 2 + AccessibilitySnapshotService.MaxFrameRefs]);
        captured.Stamped.ShouldBe(1 + AccessibilitySnapshotService.MaxFrameRefs + 1);
        captured.Snapshot.ShouldContain("\"Reserve\"");
        captured.Snapshot.Split('\n').ShouldContain("- iframe \"Slow\"");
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
        frame.Setup(f => f.EvaluateAsync<JsonElement>(It.IsAny<string>(), It.IsAny<object>()))
            .Returns(new TaskCompletionSource<JsonElement>().Task);

        var reading = new AccessibilitySnapshotService().CaptureAsync(new BoundedPage(page.Object, clock), null, "s", near: "e-7");
        await clock.AdvancePastAsync(BoundedPage.Deadline);

        await Should.ThrowAsync<PageUnresponsiveException>(reading.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private static ILocator FrameAt(List<int> startsOffered, Task<JsonElement> answer)
    {
        var frame = new Mock<IFrame>();
        frame.Setup(f => f.EvaluateAsync<JsonElement>(It.IsAny<string>(), It.IsAny<object>()))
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

    private static JsonElement Answer(string snapshot, int stamped) =>
        JsonSerializer.SerializeToElement(new { snapshot, refCount = stamped, stamped });
}