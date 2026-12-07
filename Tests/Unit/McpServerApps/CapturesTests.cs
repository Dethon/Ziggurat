using McpServerApps.Checks;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// Chromium refuses a capture now and then on a busy machine ("Unable to capture screenshot"), and a check
// that took the refusal as its own error told an app's builder the browser could not run it: twice in
// loaded runs, a check with nothing wrong in the app reported no assertions and exit 1.
public class CapturesTests
{
    private const string Refusal = "Protocol error (Page.captureScreenshot): Unable to capture screenshot";

    [Fact]
    public async Task ACaptureTheBrowserRefusedOnce_IsTakenAgain()
    {
        var asked = 0;

        await Captures.TakeAsync(
            () => ++asked == 1 ? throw new PlaywrightException(Refusal) : Task.CompletedTask,
            CancellationToken.None, TimeSpan.Zero);

        asked.ShouldBe(2);
    }

    [Fact]
    public async Task ACaptureTheBrowserKeepsRefusing_IsItsError()
    {
        var asked = 0;

        var refused = await Should.ThrowAsync<PlaywrightException>(() => Captures.TakeAsync(
            () => { asked++; throw new PlaywrightException(Refusal); }, CancellationToken.None, TimeSpan.Zero));

        refused.Message.ShouldBe(Refusal);
        asked.ShouldBe(Captures.Attempts);
    }

    [Fact]
    public async Task AnythingElseTheBrowserSays_IsNotAskedAgain()
    {
        var asked = 0;

        await Should.ThrowAsync<PlaywrightException>(() => Captures.TakeAsync(
            () => { asked++; throw new PlaywrightException("Target page, context or browser has been closed"); },
            CancellationToken.None, TimeSpan.Zero));

        asked.ShouldBe(1);
    }
}