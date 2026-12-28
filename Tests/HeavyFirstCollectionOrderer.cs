using Tests.Integration.Fixtures;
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
    // Longest first. Everything else keeps discovery order, which is what xUnit would have done with all of
    // them, with the unit classes among the integration ones (OrderTestCollections).
    private static readonly string[] _bootsSomething =
    [
        // The canary waits on a real provider: its time costs the machine nothing, so it is offered
        // a thread before the work that does.
        "OpenRouterCanaryTests",
        // So do these. One case pauses for a real minute, since Kestrel times a stalled request by its own
        // clock; the other waits most of one, since a WebSocket's pings go by the system's. Offered a thread
        // behind the chains below, they began at forty seconds.
        "TunnelTransferTests",
        "TunnelOneSidedDropTests",
        // Pauses longer than a channel's health check is given, half a minute of them.
        "TunnelledChannelPausedTests",
        "WebChatE2E.",
        // Every Camoufox collection — the shared chain, the timing pair and the isolated lanes —
        // waits on a browser container before its first test, and the class pinning a fingerprint
        // launches two of its own.
        "Playwright",
        "CamoufoxFingerprintPinTests",
        // The sandbox image's fifty-two cases behind one container: unnamed, it was offered its thread
        // anywhere from 5 s to 65 s in, and the late runs ended on it.
        "SandboxE2E",
        // The apps runner's five lanes (AppsRunnerLanes), each a chain over a container of its own, since a
        // runner takes one script at a time: its memory gate, the deadlines it waits out, a Chromium a check.
        "AppsRunner",
        // A Chromium per check, and checks held open to their limits and deadline: forty seconds and more a class.
        "AppChecks",
        // What boots nothing, eight to fourteen seconds a class: everything above waits ten seconds for its
        // containers and holds its thread meanwhile, so with chains alone in front two thirds of the machine
        // stood idle until they were up.
        // The first of them mostly wait, ten to twenty seconds each, for calls to be given up and dials to run
        // out: offered a thread at seventy seconds they only made the run's end longer.
        "TunnelWithdrawnTests",
        "McpChannelConnectionRunTests",
        "ThreadSessionDialPolicyTests",
        "BashRunnerTests",
        "McpClientManagerDialTests",
        "ChannelReceiveContractTests",
        "MultiAgentFactoryHouseholdTests",
        "ChatHubQueueTests",
        "PasskeyCeremoniesTests",
        "SugaryGlucosePollerTests",
        "ChatGptPlanTests",
        // Two unit classes that wait out real time, ten seconds each: behind the integration classes they
        // began at ninety-three seconds and the run ended on them.
        "ChatGptPlanBillingTests",
        "InsistentAnnouncementControllerTests",
        "KeysAdminTests",
        "McpSugaryServerTests",
        "SugaryGlucoseWatchEngineTests",
        "AccountPageTests",
        "AccountsCommandTests",
        "TelegramLinkingTests",
        "SugaryGlucoseLinkApiTests",
        // The sandbox image again, a container per case, one of which waits out a command's own timeout.
        "SandboxOverTunnelE2ETests",
        // Longer chains before shorter ones: there are more of these than threads, and a chain of
        // half a minute offered its thread late is what the run then ends on (EvalWebTests started
        // at 54 s behind the short classes then listed above it and finished at 100).
        "EvalWebTests",
        // The interactive scenarios' pages worked through, one of them waiting out a slow answer.
        "InteractiveCorpus",
        // A whole eval stack a case, its sandbox and an apps runner among it, and a check's Chromium.
        "EvalAppsTests",
        // The shorter half of the WebChat lanes, which end half a minute before the run however late they begin
        // here: in front they only waited for the stack beside the longer ones.
        "WebChatE2E.Flick",
        "WebChatE2E.Rewrites",
        "WebChatE2E.Sharing",
        "WebChatE2E.AdminPages",
        "WebChatE2E.SignIn",
        "WebChatE2E.DictationComposer",
        "WebChatE2E.People",
        "WebChatE2E.Members",
        "WebChatE2E.Queue",
        "WebChatE2E.Chat",
        "WebChatE2E.AppSpaces",
        // Small image builds, one after another.
        "Images.CheckoutImagesTests",
        "SugaryClip",
        "DashboardE2E",
        "DashboardAdminE2E",
        // The Lemonade container's chain by name: "Lemonade" matches nineteen classes.
        "LemonadeEntrypointConfigTests",
        // The speaker extractor's container, seconds to load its model: offered a thread last, it ended the run.
        "TseExtractorServiceTests",
        // The longest classes that start nothing but their own in-process servers: a class is
        // serialised, so its sum is its length.
        "McpWebBrowseAsMeTests",
        // Classes of fifty and more quick cases, each starting servers of its own: a case waits its turn for a
        // thread like any other, so behind the run's flood of short classes they spread to three times their
        // sum, and offered threads at sixty seconds they ended the run at ninety-seven.
        "AppsAsksTests",
        "ChatHubTopicVisibilityTests",
        "TunnelResumeTrustTests",
        "TunnelWireTests",
        "TunnelRelayTests",
        // A Chromium per case, ten of them: about ten seconds alone, more under the full run.
        "AppsServingInABrowserTests",
        // An apps server a case, a Chromium in some: each class ten seconds or more under the full run.
        "AppsNotifications",
        // Home Assistant cold-starts on a freshly seeded /config and does not serve its API until
        // the integration loader has run — seconds on an idle machine, but it was being offered a
        // thread behind every unit test and then racing a three-minute readiness cap against a
        // daemon busy starting everything else. It boots something, so it belongs here.
        HomeAssistantFixture.Collection,
        // The integration classes that otherwise start last and end the run.
        "HouseholdMigrationCommandTests",
        "SugaryPeopleApiTests",
        "HouseholdChannelServersTests",
        // A file copied each way while its connection keeps dropping.
        "TunnelCopyTests",
        // A drop at each step of a session build, for each kind of server, and the rest of a pause: two halves
        // of some forty seconds under the full run.
        "TunnelPausedTests",
        "TunnelPausedStepsTests",
        "Lemonade",
        // An ffmpeg run a case and stills besides: fifteen seconds under the full run, and left unnamed it
        // began at eighty-five and ended two seconds after everything else had.
        "FfmpegVideoReaderTests",
        // Classes of several seconds that start nothing but servers of their own, longest first. Left in
        // discovery order they were handed a thread only once the chains above let one go, at sixty to
        // ninety-five seconds, and the run ended on them.
        "HouseholdConfigurationTests",
        "HouseholdSpacesAdminTests",
        "AppWritesApiTests",
        "ReadAheadTests",
        "SugaryEstimateApiTests",
        "HouseholdMembersAdminTests",
        "SugaryAppAccessTests",
        "HouseholdAgentsAdminTests",
        "AppsViewerSettingsCheckTests",
        "TunnelResumeTests",
        "SugaryDoseApiTests",
        "WebLoginHandoffTests",
        "HandoffViewTests",
        // Each waits on Docker, for a container of the pool's or of its own.
        "RedisSharingTests",
        "HostMountDirectoryAsRootTests",
        "TunnelCredentialsTests",
        "AppReadsApiTests",
        "AppsServingTests",
        "TunnelFlowTests",
        // Three to nine seconds each.
        "AccountsAwayTests",
        "ChatGptPlanSocketTests",
        "ReplyThroughAReconnectTests",
        "ServiceWorkerInstallTests",
        "McpWebSearchHouseholdKeyTests",
        "AppPageCallsTests",
        "SugaryWidgetApiTests",
        "CallHouseholdTests",
        "McpAppsServerTests",
        "SugaryProfileApiTests",
        "AppsPublishingTests",
        "FfmpegAudioReaderTests",
        "HouseholdSpeechRelayTests",
        // The last class in discovery order, three seconds behind a container of its own: unnamed it
        // began once everything else had ended, and the run waited for it alone.
        "McpLibraryServerTests",
    ];

    // The unit classes that wait out real time, seconds each: before the rest, or the run ends on them.
    private static readonly string[] _waits =
    [
        "ChatHubSignedInTests",
        "WakeArbiterTests",
        "OpenRouterChatClientSilentHostTests",
        "AlertRelayTests",
        "LemonadeAnswerWaitTests",
        "OpenRouterChatClientCompactionTests",
        "TurnSenderTests",
        "RequestApprovalToolTests",
        "FollowedReplyTests",
        "SatelliteConnectionTests",
        "TabProtocolTests",
        "BareActionTests",
        "SugaryFileSystemQueryTests",
        "MetricsHubBinderTests",
        "PlaybackQueueOutcomeTests",
        "ChatHubSpacesTests",
        "HomeAssistantClientRetryTests",
        "OpenRouterChatClientSharedHandlerTests",
        "ChatLiveConnectionTests",
        "VoiceModeEffectTests",
        "ConversationUsageTests",
        "ArmedClockTests",
        "OpenTopicEffectTests",
        "ReturnedMessagesTests",
    ];

    // The unit classes mostly wait on each other: all 48 threads of them use two fifths of the machine, and
    // offered theirs last they left the run's end half idle. They are dealt out evenly among the integration
    // classes the list above does not name.
    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections)
    {
        var byRank = testCollections.ToLookup(c => Rank(c.DisplayName));
        var named = Enumerable.Range(0, _bootsSomething.Length).SelectMany(rank => byRank[rank]);
        var others = byRank[Others].ToList();
        var units = byRank[Units].ToList();
        return
        [
            .. named, .. byRank[Waits],
            .. Spread(others).Concat(Spread(units)).OrderBy(placed => placed.At).Select(placed => placed.Collection)
        ];
    }

    private static IEnumerable<(ITestCollection Collection, double At)> Spread(List<ITestCollection> collections) =>
        collections.Select((collection, i) => (collection, (i + 0.5) / collections.Count));

    private static int Others => _bootsSomething.Length;
    private static int Waits => _bootsSomething.Length + 1;
    private static int Units => _bootsSomething.Length + 2;

    private static int Rank(string displayName)
    {
        // The most specific name decides: a lane named apart from the rest of its kind goes where it is named.
        var name = _bootsSomething.Where(part => displayName.Contains(part, StringComparison.Ordinal)).MaxBy(part => part.Length);
        var index = Array.IndexOf(_bootsSomething, name);
        return index >= 0 ? index
            : !displayName.Contains("Tests.Unit.", StringComparison.Ordinal) ? Others
            : _waits.Any(wait => displayName.EndsWith(wait, StringComparison.Ordinal)) ? Waits
            : Units;
    }
}