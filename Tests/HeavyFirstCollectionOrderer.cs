using Xunit.Abstractions;

[assembly: TestCollectionOrderer("Tests.HeavyFirstCollectionOrderer", "Tests")]

namespace Tests;

// The run is as long as its longest collection, and the longest ones here are the two that have to
// bring something up before they can begin: the WebChat compose stack and the lemonade container.
// xUnit hands collections out in discovery order and fills every thread it has, so those two were
// starting behind three and a half thousand unit tests — the stack's containers were still booting
// at half a minute in, and everything waiting on them finished that much later.
//
// Ordering is not scheduling: this only decides who is offered a thread first, and the unit tests
// still run in parallel beside them. What it buys is that a boot which nothing can shorten is
// already underway while the cheap work goes past it, instead of after.
public class HeavyFirstCollectionOrderer : ITestCollectionOrderer
{
    // Longest first, and only the ones whose cost is a container. Everything else keeps discovery
    // order, which is what xUnit would have done with all of them.
    private static readonly string[] _bootsSomething =
    [
        // The canary waits on a real provider: its time costs the machine nothing, so it is offered
        // a thread before the work that does.
        "OpenRouterCanaryTests",
        "WebChatE2E.",
        // Every Camoufox collection — the shared chain, the timing pair and the isolated lanes —
        // waits on a browser container before its first test, and the class pinning a fingerprint
        // launches two of its own.
        "Playwright",
        "CamoufoxFingerprintPinTests",
        // The sandbox image's fifty-two cases behind one container: unnamed, it was offered its thread
        // anywhere from 5 s to 65 s in, and the late runs ended on it.
        "SandboxE2E",
        // The apps runner's four lanes (AppsRunnerLanes), each a chain over a container of its own, since a
        // runner takes one script at a time: its memory gate, the deadlines it waits out, a Chromium a check.
        "AppsRunner",
        // The sandbox image again, a container per case, one of which waits out a command's own timeout.
        "SandboxOverTunnelE2ETests",
        // Longer chains before shorter ones: there are more of these than threads, and a chain of
        // half a minute offered its thread late is what the run then ends on (EvalWebTests started
        // at 54 s behind the short classes then listed above it and finished at 100).
        "EvalWebTests",
        // A whole eval stack a case, its sandbox and an apps runner among it, and a check's Chromium.
        "EvalAppsTests",
        // A dozen small image builds in one class.
        "Images.CheckoutImagesTests",
        "SugaryClip",
        "DashboardE2E",
        "DashboardAdminE2E",
        // The Lemonade container's chain by name: "Lemonade" matches nineteen classes.
        "LemonadeEntrypointConfigTests",
        // The longest classes that start nothing but their own in-process servers: a class is
        // serialised, so its sum is its length.
        "McpWebBrowseAsMeTests",
        // A Chromium per check, and checks held open to their limits and deadline.
        "AppChecksTests",
        // A Chromium per case, ten of them: about ten seconds alone, more under the full run.
        "AppsServingInABrowserTests",
        // An apps server a case, a Chromium in some: each class ten seconds or more under the full run.
        "AppsNotifications",
        // Home Assistant cold-starts on a freshly seeded /config and does not serve its API until
        // the integration loader has run — seconds on an idle machine, but it was being offered a
        // thread behind every unit test and then racing a three-minute readiness cap against a
        // daemon busy starting everything else. It boots something, so it belongs here.
        "HomeAssistantClientTests",
        // The integration classes that otherwise start last and end the run.
        "HouseholdMigrationCommandTests",
        "SugaryPeopleApiTests",
        "HouseholdChannelServersTests",
        // Three seeds of three seconds each: the cuts take the time they take.
        "TunnelRandomCutsTests",
        // A drop at each step of a session build, for each kind of server: some twenty seconds together.
        "TunnelPausedTests",
        // Calls given up while a tunnel is down, each with a server, a machine or a sandbox's port of its own.
        "TunnelWithdrawnTests",
        // One case pauses for a real minute, since Kestrel times a stalled request by its own clock.
        "TunnelTransferTests",
        // A minute of real time: a WebSocket's pings go by the system's clock.
        "TunnelOneSidedDropTests",
        // Pauses longer than a channel's health check is given.
        "TunnelledChannelPausedTests",
        // Eighty-one hub cases, a quarter-second settle in most: twelve seconds in one class, and late
        // in discovery order, so it started at 65 s and was the run's last class to finish.
        "ChatHubQueueTests",
        "Lemonade",
    ];

    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
        testCollections.OrderBy(c => Rank(c.DisplayName));

    private static int Rank(string displayName)
    {
        var index = Array.FindIndex(
            _bootsSomething, prefix => displayName.Contains(prefix, StringComparison.Ordinal));
        return index < 0 ? _bootsSomething.Length : index;
    }
}