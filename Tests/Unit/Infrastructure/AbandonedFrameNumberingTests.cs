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
        page.Setup(p => p.EvaluateAsync<JsonElement>(It.IsAny<string>(), It.IsAny<object>()))
            .ReturnsAsync((string _, object args) =>
            {
                var token = JsonSerializer.SerializeToElement(args).GetProperty("slotToken").GetString();
                return Answer(
                    $"- button \"Outside\" [ref=e-1]\n- iframe \"Slow\" \u27e6frame:{token}:0\u27e7\n- iframe \"Quick\" \u27e6frame:{token}:1\u27e7",
                    stamped: 1);
            });
        page.Setup(p => p.Locator(It.Is<string>(s => s.EndsWith(":0']")), It.IsAny<PageLocatorOptions>()))
            .Returns(FrameAt(startsOffered, new TaskCompletionSource<JsonElement>().Task));
        page.Setup(p => p.Locator(It.Is<string>(s => s.EndsWith(":1']")), It.IsAny<PageLocatorOptions>()))
            .Returns(FrameAt(startsOffered, Task.FromResult(Answer("- button \"Reserve\" [ref=e-502]", stamped: 1))));
        var service = new AccessibilitySnapshotService(frameDeadline: TimeSpan.FromMilliseconds(50));

        var captured = await service.CaptureAsync(page.Object, null, "s", startNumber: 1, augmentRefs: true);

        startsOffered.ShouldBe([2, 2 + AccessibilitySnapshotService.MaxFrameRefs]);
        captured.Stamped.ShouldBe(1 + AccessibilitySnapshotService.MaxFrameRefs + 1);
        captured.Snapshot.ShouldContain("\"Reserve\"");
        captured.Snapshot.Split('\n').ShouldContain("- iframe \"Slow\"");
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