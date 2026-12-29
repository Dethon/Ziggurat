using System.Diagnostics;
using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A page that had once said it was leaving and did not kept every later action waiting for a page that
// was never coming, three navigation waits each.
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class StaleLeavingMarkTests(IsolatedSessionBrowserFixture fixture)
{
    // What an action held by the mark would wait out, far past what one takes on a busy machine: over eight seconds,
    // with two suites at once.
    private static readonly TimeSpan _heldFor = TimeSpan.FromSeconds(30);

    // The page starts a download by its own script, between two calls: it says it is leaving, and stays.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task APageThatSaidItWasLeavingAndStayed_DoesNotHoldTheNextAction()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var handedOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await StalledSite.WithPageAsync(fixture, handedOver.SetResult, async (browser, sessionId, snapshot) =>
        {
            await browser.EvaluateOnSessionAsync(sessionId, "() => { document.getElementById('file').click(); }");
            await handedOver.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var watch = Stopwatch.StartNew();
            var pressed = await browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Plain")));
            watch.Stop();

            pressed.Status.ShouldBe(WebActionStatus.Success, pressed.ErrorMessage);
            pressed.Snapshot.ShouldNotBeNull().ShouldContain("Pressed");
            watch.Elapsed.ShouldBeLessThan(_heldFor);
        }, deadline: _heldFor);
    }
}