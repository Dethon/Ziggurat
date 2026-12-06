using Microsoft.Playwright;

namespace McpServerApps.Checks;

// Chromium refuses a capture now and then while the machine is busy ("Unable to capture screenshot"), with
// nothing wrong in the page: asked again a moment later it takes it. A refusal that went straight to the
// check's error told an app's builder the browser could not run the check at all.
internal static class Captures
{
    internal const int Attempts = 3;

    private const string Refusal = "Unable to capture screenshot";
    private static readonly TimeSpan _pause = TimeSpan.FromMilliseconds(250);

    // A loop, since each attempt waits on the one before it.
    internal static async Task TakeAsync(Func<Task> capture, CancellationToken stopped, TimeSpan? pause = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await capture();
                return;
            }
            catch (PlaywrightException refused)
                when (attempt < Attempts && refused.Message.Contains(Refusal, StringComparison.Ordinal))
            {
                await Task.Delay(pause ?? _pause, stopped);
            }
        }
    }
}