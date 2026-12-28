using System.Reactive.Linq;
using Domain.DTOs.Channel;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.State;

public sealed class InitializationEffectTests : IDisposable
{
    private static readonly AgentCatalogEntry _agentOne = new("agent-1", "Agent One", null);
    private static readonly AgentCatalogEntry _agentTwo = new("agent-2", "Agent Two", null);

    private readonly CallRecorder _calls = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly ConnectionStore _connectionStore;
    private readonly TopicsStore _topicsStore;
    private readonly StreamingStore _streamingStore;
    private readonly SpaceStore _spaceStore;
    private readonly FakeChatLiveConnection _liveConnection;
    private readonly FakeAgentService _agentService;
    private readonly FakeTopicService _topicService;
    private readonly FakeConfigService _configService;
    private readonly FakeLocalStorageService _localStorage;
    private readonly FakeStreamResumeService _streamResumeService;
    private readonly FakePushSubscriptionService _pushService;
    private readonly FakeLaunchLink _launch = new();
    private readonly RecordingLogger<InitializationEffect> _logger = new();
    private readonly TopicListReader _topicList;
    private readonly FakeLastVisitStorage _storage = new();
    private readonly LastVisitEffect _lastVisit;
    private readonly InitializationEffect _effect;
    private readonly ArmedClock _time = new();

    public InitializationEffectTests()
    {
        _connectionStore = new ConnectionStore(_dispatcher);
        _topicsStore = new TopicsStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);
        _spaceStore = new SpaceStore(_dispatcher);

        _liveConnection = new FakeChatLiveConnection(_calls);
        _agentService = new FakeAgentService(_calls);
        _topicService = new FakeTopicService(_calls);
        _configService = new FakeConfigService();
        _localStorage = new FakeLocalStorageService(_calls);
        _streamResumeService = new FakeStreamResumeService();
        _pushService = new FakePushSubscriptionService();

        var messagesStore = new MessagesStore(_dispatcher);
        var topicStreams = new TopicStreams(_dispatcher, messagesStore);
        _lastVisit = new LastVisitEffect(
            _dispatcher, _topicsStore, messagesStore, _streamingStore, topicStreams, _spaceStore,
            new UserIdentityStore(_dispatcher), _connectionStore, _storage, new FakeOpenTopicMemory(), _launch, new FakePageReload(),
            _time, new RecordingLogger<LastVisitEffect>());
        _topicList = new TopicListReader(
            _dispatcher, _topicsStore, _spaceStore, _topicService, _streamResumeService, _time,
            new RecordingLogger<TopicListReader>());
        _effect = new InitializationEffect(
            _dispatcher,
            _connectionStore,
            _liveConnection,
            _agentService,
            _topicService,
            _configService,
            _localStorage,
            _streamResumeService,
            _pushService,
            _spaceStore,
            _topicList,
            topicStreams,
            _launch,
            _lastVisit,
            _logger,
            _time);
    }

    [Fact]
    public async Task HandleInitializeAsync_FirstLoad_RunsTheStepsInOrder()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [_agentOne];
        _topicService.SeedTopic(TestChat.Topic("topic-1"));
        using var switcher = _dispatcher.RegisterHandler<LoadSwitcher>(_ => _calls.Record("load-switcher"));
        _calls.Reset();

        await _effect.HandleInitializeAsync();

        // Nothing between the connect and the rest: the hub took the person from the proxy's
        // headers as the connection arrived, so there is nobody to name and nothing to wait for.
        _calls.Calls.ShouldBe(
        [
            "connect",
            "spaces",
            "join:default",
            "agents",
            // No agentConfigPatch read here: per-agent settings hang off SetAgents, which
            // AgentSettingsEffect handles, so they load on every catalog rather than this one.
            "storage-get:selectedAgentId",
            "topics:agent-1",
            // No history: opening the client costs one page of rows and nothing per
            // conversation. A transcript is fetched when its conversation is opened.
            // The space switcher's list last: the hub answers a connection's calls one at a time, and
            // its ask waits on the apps server, so it never stands in front of the chat's own.
            "load-switcher"
        ]);
    }

    // On a line where every answer is a second away, asked one after another they were most of what an open
    // took. A page drawn from its last visit knows the space it is in, and asks to join it with the rest.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleInitializeAsync_WhatWaitsForNoAnswer_IsAskedAtOnce(bool drawnFromItsLastVisit)
    {
        _topicService.WithSpace("default");
        _topicService.SpacesGate = new TaskCompletionSource();
        _agentService.Agents = [_agentOne];
        if (drawnFromItsLastVisit)
        {
            _dispatcher.Dispatch(new SpaceValidated("default", "Home", "#aa5500"));
        }

        _calls.Reset();

        var loading = _effect.HandleInitializeAsync();
        _calls.Calls.ShouldBe(
            drawnFromItsLastVisit ? ["connect", "spaces", "join:default", "agents"] : ["connect", "spaces", "agents"]);
        _topicService.SpacesGate.SetResult();
        await loading;

        _topicService.JoinedSpaces.ShouldBe(["default"]);
        _topicsStore.State.SelectedAgentId.ShouldBe("agent-1");
    }

    // The connection is often made before the device's copy is read, and that is the hub answering nothing yet:
    // the copy was thrown away for it, and the conversation the page was reloaded on gave way to a new one's
    // greeting until the hub's list came.
    [Fact]
    public async Task HandleInitializeAsync_ConnectedBeforeTheDeviceIsRead_DrawsTheLastVisitAndThenAsksTheHub()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [LastVisits.Agent];
        _topicService.SeedTopic(TestChat.Topic("topic-1"));
        _storage.Kept[LastVisit.KeyOf("default")] = LastVisitJson.Write(LastVisits.Of("topic-1", "topic-1"));
        _storage.Kept[KeptConversation.KeyOf("topic-1")] = LastVisitJson.Write(LastVisits.Kept("topic-1", "where we left it"));
        _storage.ReadGate = new TaskCompletionSource();
        _calls.Reset();

        var loading = _effect.HandleInitializeAsync();
        _dispatcher.Dispatch(new ConnectionConnected());
        await Tests.Eventually.Settle();
        _calls.Calls.ShouldBe(["connect"]);
        var shown = new List<string?>();
        using var watching = _topicsStore.StateObservable.Skip(1).Subscribe(state => shown.Add(state.SelectedTopicId));
        _storage.ReadGate.SetResult();
        await loading;

        shown.Distinct().ShouldBe(["topic-1"]);
        _calls.Calls.Take(4).ShouldBe(["connect", "spaces", "join:default", "agents"]);
    }

    // A browser's storage has been known to hang as the app starts, and the hub alone can load the page.
    [Fact]
    public async Task HandleInitializeAsync_TheDeviceNeverRead_LoadsFromTheHubAllTheSame()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [_agentOne];
        _storage.ReadGate = new TaskCompletionSource();

        var loading = _effect.HandleInitializeAsync();
        await _time.AdvancePastAsync(InitializationEffect.LongestDraw);
        await loading;

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-1");
    }

    // The space it was in is gone since: joined on the last visit's word, it is refused, and the page opens on
    // the household's first as it always did.
    [Fact]
    public async Task HandleInitializeAsync_TheLastVisitsSpaceIsGone_OpensTheHouseholdsFirst()
    {
        _topicService.WithSpace("default");
        _topicService.RefusedSpaces.Add("garden");
        _agentService.Agents = [_agentOne];
        _dispatcher.Dispatch(new SpaceValidated("garden", "Garden", "#aa5500"));

        await _effect.HandleInitializeAsync();

        _topicService.JoinedSpaces.ShouldBe(["default"]);
        _spaceStore.State.CurrentSlug.ShouldBe("default");
        _topicsStore.State.SelectedAgentId.ShouldBe("agent-1");
    }

    // A page drawn from the device's copy can be turned to another list before the hub has answered anything,
    // and the ordinary one landed under its heading.
    [Fact]
    public async Task HandleInitializeAsync_TheArchiveOpenedOnTheKeptVisit_IsTheListRead()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [LastVisits.Agent];
        _topicService.SeedTopic(TestChat.Topic("topic-ordinary"));
        _topicService.SeedTopic(TestChat.Topic("topic-archived", chatId: 2, threadId: 2));
        _topicService.ArchivedTopicIds.Add("topic-archived");
        _dispatcher.Dispatch(new SpaceValidated("default", "Home", "#aa5500"));
        _dispatcher.Dispatch(LastVisits.Restored(null, "topic-ordinary"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));

        await _effect.HandleInitializeAsync();

        _topicsStore.State.ShowingArchived.ShouldBeTrue();
        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-archived"]);
    }

    // Settling on another agent than the kept visit's is a switch too, which reads the new agent's list as the
    // first load does.
    [Fact]
    public async Task HandleInitializeAsync_OnAnotherAgentThanTheKeptVisits_FetchesItsListOnce()
    {
        using var switching = new AgentSelectionEffect(
            _topicsStore, _dispatcher, new FakeChatSessionService(), _localStorage, _spaceStore, _topicList,
            new RecordingLogger<AgentSelectionEffect>());
        _topicService.WithSpace("default", defaultAgent: "agent-2");
        _agentService.Agents = [_agentOne, _agentTwo];
        _topicService.SeedTopic(TestChat.Topic("topic-2", agentId: "agent-2"));
        _dispatcher.Dispatch(LastVisits.Restored(null, "topic-1"));
        _topicService.PageGate = new TaskCompletionSource();

        var loading = _effect.HandleInitializeAsync();
        await Tests.Eventually.Until(() => _calls.Calls.Contains("topics:agent-2"), "the first page to be asked for");
        await Tests.Eventually.Settle();
        _topicService.PageGate.SetResult();
        await loading;

        _calls.Calls.Count(call => call == "topics:agent-2").ShouldBe(1);
        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-2"]);
    }

    [Fact]
    public async Task HandleInitializeAsync_PushSubscriptionHangs_StillFinishesTheRest()
    {
        _topicService.WithSpace("default");
        _configService.Config = new AppConfig(null, "vapid-public-key");
        _pushService.BlockUntilReleased = true;
        _agentService.Agents = [_agentOne];

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-1");
        await _pushService.SubscribeCalled.WaitAsync(TimeSpan.FromSeconds(5));
        _pushService.SubscribedVapidKey.ShouldBe("vapid-public-key");
    }

    [Fact]
    public async Task HandleInitializeAsync_StreamResumeHangs_StillFinishesTheRest()
    {
        _topicService.WithSpace("default");
        _streamResumeService.BlockUntilReleased = true;
        _agentService.Agents = [_agentOne];
        _topicService.SeedTopic(TestChat.Topic("topic-1"));
        _topicService.LiveTopicIds.Add("topic-1");

        await _effect.HandleInitializeAsync();

        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-1"]);
        _streamResumeService.ResumedTopicIds.ShouldBe(["topic-1"]);
    }

    [Fact]
    public async Task HandleInitializeAsync_ASlugThatIsNoneOfTheHouseholdsSpaces_OpensItsFirstSpace()
    {
        _topicService.WithSpace("kitchen", name: "Kitchen").WithSpace("default", name: "Main");
        _dispatcher.Dispatch(new SelectSpace("ghost"));
        _calls.Reset();

        await _effect.HandleInitializeAsync();

        _calls.Calls.ShouldBe(["connect", "spaces", "join:kitchen", "agents"]);
        _spaceStore.State.CurrentSlug.ShouldBe("kitchen");
        _spaceStore.State.SpaceName.ShouldBe("Kitchen");
    }

    // The household names an agent for the space, and nobody picked another in it.
    [Fact]
    public async Task HandleInitializeAsync_ASpaceWithADefaultAgent_OpensOnIt()
    {
        _topicService.WithSpace("default").WithSpace("kitchen", name: "Kitchen", defaultAgent: "agent-2");
        _dispatcher.Dispatch(new SelectSpace("kitchen"));
        _agentService.Agents = [_agentOne, _agentTwo];

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-2");
        _calls.Calls.ShouldContain("topics:agent-2");
    }

    // A space that names no agent, on a device that never picked one, opens on the agent the
    // household answers by default - not on whichever it lists first, which in the home is Jack, the
    // download assistant, while the Agents page says Jonas answers by default.
    [Fact]
    public async Task HandleInitializeAsync_ASpaceNamingNoAgent_OpensOnTheHouseholdsDefault()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [_agentOne, _agentTwo with { IsHouseholdDefault = true }];

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-2");
    }

    // Topics are listed per agent, so a notification's tap opens the app on the agent whose
    // conversation it names, whatever the space would have opened on.
    [Fact]
    public async Task HandleInitializeAsync_AnAddressNamingAConversation_OpensOnItsAgent()
    {
        _topicService.WithSpace("kitchen", name: "Kitchen", defaultAgent: "agent-1");
        _dispatcher.Dispatch(new SelectSpace("kitchen"));
        _localStorage.Seed("selectedAgentId:kitchen", "agent-1");
        _agentService.Agents = [_agentOne, _agentTwo];
        _launch.Topic = new LaunchTopic("agent-2", "topic-9");

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-2");
        _calls.Calls.ShouldContain("topics:agent-2");
        _localStorage.Values.GetValueOrDefault("selectedAgentId:kitchen").ShouldBe("agent-1");
    }

    [Fact]
    public async Task HandleInitializeAsync_AnAddressNamingAnAgentTheHouseholdLacks_OpensAsEver()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [_agentOne, _agentTwo];
        _launch.Topic = new LaunchTopic("agent-gone", "topic-9");

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-1");
    }

    [Fact]
    public async Task HandleInitializeAsync_APickInTheSpace_WinsOverItsDefaultAgent()
    {
        _topicService.WithSpace("kitchen", name: "Kitchen", defaultAgent: "agent-2");
        _dispatcher.Dispatch(new SelectSpace("kitchen"));
        _localStorage.Seed("selectedAgentId:kitchen", "agent-1");
        _agentService.Agents = [_agentOne, _agentTwo];

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-1");
    }

    // A default agent the household no longer runs is no agent to open on.
    [Fact]
    public async Task HandleInitializeAsync_ASpacesDefaultAgentIsNotInTheCatalog_OpensOnTheFirst()
    {
        _topicService.WithSpace("default", defaultAgent: "agent-gone");
        _agentService.Agents = [_agentOne, _agentTwo];

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-1");
    }

    [Fact]
    public async Task HandleInitializeAsync_UnknownSpaceWithNoFallback_DoesNotJoin()
    {
        _dispatcher.Dispatch(new SelectSpace("ghost"));

        await _effect.HandleInitializeAsync();

        _topicService.JoinedSpaces.ShouldBeEmpty();
    }

    // Opened in the not-live window, the nudge finishes what first load could not, as the list it
    // once carried did.
    [Fact]
    public async Task HandleInitializeAsync_TheCatalogWasNotLive_ALaterAgentsUpdatedCompletesInitialization()
    {
        _topicService.WithSpace("default");
        _agentService.NotLive = true;
        _topicService.SeedTopic(TestChat.Topic("topic-1"));
        await _effect.HandleInitializeAsync();

        _agentService.NotLive = false;
        _agentService.Agents = [_agentOne];
        _dispatcher.Dispatch(new AgentsUpdated());

        await TestChat.Eventually(() => _topicsStore.State.SelectedAgentId == "agent-1");
        await TestChat.Eventually(() => _topicsStore.State.Topics.Count == 1);
    }

    // Nothing broadcasts SetAgents on its own — the agent has to re-register for that. The
    // client cannot wait on that; the next connection epoch has to retry the fetch itself, or
    // the sidebar stays empty until a manual reload.
    [Fact]
    public async Task HandleInitializeAsync_TheCatalogWasNotLive_TheNextEpochRetriesAndCompletesInitialization()
    {
        _topicService.WithSpace("default");
        _agentService.NotLive = true;
        _topicService.SeedTopic(TestChat.Topic("topic-1"));
        _topicService.SetHistory(10, 20, TestChat.HistoryMessage("m-1", "first"));
        await _effect.HandleInitializeAsync();
        _dispatcher.Dispatch(new ConnectionConnected());
        _topicsStore.State.SelectedAgentId.ShouldBeNull();

        _agentService.NotLive = false;
        _agentService.Agents = [_agentOne];
        _dispatcher.Dispatch(new ConnectionClosed());
        _dispatcher.Dispatch(new ConnectionConnected());

        await TestChat.Eventually(() => _topicsStore.State.SelectedAgentId == "agent-1");
        await TestChat.Eventually(() => _topicsStore.State.Topics.Count == 1);
    }

    // A page opened while the hub restarts (a deploy) fails its first connect, and the connection
    // keeps trying on its own. Its first epoch is the first live one this page ever had: the spaces,
    // the agents and the topics are all still owed, not only a catalog. It used to come up Connected
    // with no agents and stay that way.
    [Fact]
    public async Task HandleInitializeAsync_TheFirstConnectFailed_TheFirstEpochFinishesInitialization()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [_agentOne];
        _topicService.SeedTopic(TestChat.Topic("topic-1"));
        _liveConnection.ThrowOnConnect = new HttpRequestException("502 Bad Gateway");
        await Should.ThrowAsync<HttpRequestException>(() => _effect.HandleInitializeAsync());

        _liveConnection.ThrowOnConnect = null;
        _dispatcher.Dispatch(new ConnectionConnected());

        await TestChat.Eventually(() => _topicsStore.State.SelectedAgentId == "agent-1");
        await TestChat.Eventually(() => _topicsStore.State.Topics.Count == 1);
        _topicService.JoinedSpaces.ShouldBe(["default"]);
    }

    // A retry that also comes up not live must not clear the awaiting flag — the epoch after
    // that one is still owed a retry.
    [Fact]
    public async Task HandleInitializeAsync_TheRetryIsAlsoNotLive_TheEpochAfterThatStillRetries()
    {
        _topicService.WithSpace("default");
        _agentService.NotLive = true;
        await _effect.HandleInitializeAsync();
        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionClosed());
        _dispatcher.Dispatch(new ConnectionConnected());
        _topicsStore.State.SelectedAgentId.ShouldBeNull();

        _agentService.NotLive = false;
        _agentService.Agents = [_agentOne];
        _dispatcher.Dispatch(new ConnectionClosed());
        _dispatcher.Dispatch(new ConnectionConnected());

        await TestChat.Eventually(() => _topicsStore.State.SelectedAgentId == "agent-1");
    }

    // A reconnect both retries the catalog fetch and carries the agent's re-registration
    // broadcast with it. Only one of the two may finish the deferred initialization: running it
    // twice fetches every topic again and re-selects the agent, which drops the conversation the
    // user is reading.
    [Fact]
    public async Task HandleInitializeAsync_ARetryAndABroadcastOnTheSameEpoch_CompleteInitializationOnce()
    {
        _topicService.WithSpace("default");
        _agentService.NotLive = true;
        _topicService.SeedTopic(TestChat.Topic("topic-1"));
        await _effect.HandleInitializeAsync();
        _dispatcher.Dispatch(new ConnectionConnected());

        _agentService.NotLive = false;
        _agentService.Agents = [_agentOne];
        _agentService.Gate = new TaskCompletionSource();
        _dispatcher.Dispatch(new ConnectionClosed());
        _dispatcher.Dispatch(new ConnectionConnected());

        _dispatcher.Dispatch(new SetAgents([_agentOne]));
        await TestChat.Eventually(() => _topicsStore.State.SelectedAgentId == "agent-1");
        _dispatcher.Dispatch(new SelectTopic("topic-1"));
        _calls.Reset();

        _agentService.Gate.SetResult();

        await Task.Delay(50);
        _calls.Calls.ShouldNotContain(call => call.StartsWith("topics:"));
        _topicsStore.State.SelectedTopicId.ShouldBe("topic-1");
    }

    // The deferred completion belongs to a first load that could not fetch the catalog. A first
    // load that did fetch it has already selected and loaded, so the broadcasts that follow must
    // not load everything again.
    [Fact]
    public async Task HandleInitializeAsync_TheCatalogWasLive_ALaterSetAgentsLoadsNothingAgain()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [_agentOne];
        _topicService.SeedTopic(TestChat.Topic("topic-1"));
        await _effect.HandleInitializeAsync();
        _calls.Reset();

        _dispatcher.Dispatch(new SetAgents([_agentOne]));

        await Task.Delay(50);
        _calls.Calls.ShouldNotContain(call => call.StartsWith("topics:"));
    }

    [Fact]
    public async Task HandleInitializeAsync_NoAgents_SelectsNothingAndLoadsNoTopics()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [];

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBeNull();
        _calls.Calls.ShouldNotContain(call => call.StartsWith("topics:"));
    }

    [Fact]
    // What the space opened on is not the person's pick until they pick it, so a default the
    // household sets later still reaches them.
    public async Task HandleInitializeAsync_SavedAgentIsGone_FallsBackToTheFirstWithoutRememberingIt()
    {
        _topicService.WithSpace("default");
        _localStorage.Seed("selectedAgentId", "agent-gone");
        _agentService.Agents = [_agentOne, _agentTwo];

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-1");
        _localStorage.Values["selectedAgentId"].ShouldBe("agent-gone");
    }

    [Fact]
    public async Task HandleInitializeAsync_SavedAgentIsInTheCatalog_SelectsItWithoutRewriting()
    {
        _topicService.WithSpace("default");
        _localStorage.Seed("selectedAgentId", "agent-2");
        _agentService.Agents = [_agentOne, _agentTwo];
        _calls.Reset();

        await _effect.HandleInitializeAsync();

        _topicsStore.State.SelectedAgentId.ShouldBe("agent-2");
        _calls.Calls.ShouldNotContain("storage-set:selectedAgentId");
    }

    [Fact]
    public async Task Dispatch_Initialize_FaultIsLoggedRatherThanDiscarded()
    {
        _topicService.WithSpace("default");
        _agentService.ThrowOnGetAgents = new InvalidOperationException("agent list unavailable");

        _dispatcher.Dispatch(new Initialize());

        var entry = await _logger.WaitForEntryAsync();
        entry.Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("agent list unavailable");
    }

    // The hub answered, but could not read the household just then (the accounts service slow, a
    // session check refused for a moment): the connection stays live, so nothing else would ever
    // finish the load — a person was left on an empty, "Connected" page with no agent and no topic
    // until they reloaded. The first load asks again, later, until it is answered.
    [Fact]
    public async Task HandleInitializeAsync_TheHubCouldNotReadTheHousehold_AsksAgainUntilItCan()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [_agentOne];
        _agentService.ThrowOnGetAgents = new Microsoft.AspNetCore.SignalR.HubException("This household's agents could not be read right now.");
        _agentService.ThrowTimes = 2;

        var loading = _effect.HandleInitializeAsync();
        await _time.AdvancePastAsync(InitializationEffect.FirstRetryDelay);
        await _time.AdvancePastAsync(InitializationEffect.FirstRetryDelay * 2);
        await loading;

        _calls.Calls.Count(c => c == "agents").ShouldBe(3);
        _calls.Calls.ShouldContain("topics:agent-1");
    }

    [Fact]
    public async Task Disposed_StopsHandlingInitialize()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [_agentOne];
        _effect.Dispose();
        _lastVisit.Dispose();

        _dispatcher.Dispatch(new Initialize());

        await Task.Delay(50);
        _liveConnection.ConnectCalls.ShouldBe(0);
    }

    // The connect HandleInitializeAsync awaits directly can throw (offline at first load). The
    // epoch that later becomes live — via a rebuild the live connection runs on its own — is
    // then not the one the inline steps below already covered, so recovery has to run for it
    // or nobody ever registers the user or joins the space.
    [Fact]
    public async Task HandleInitializeAsync_InitialConnectThrows_ALaterEpochStillTriggersRecovery()
    {
        _topicService.WithSpace("default");
        _agentService.Agents = [_agentOne];
        _liveConnection.ThrowOnConnect = new InvalidOperationException("offline at first load");
        var recovery = new FakeSessionRecovery();
        using var sessionRecoveryEffect = new SessionRecoveryEffect(
            _connectionStore, recovery, new RecordingLogger<SessionRecoveryEffect>());

        await Should.ThrowAsync<InvalidOperationException>(() => _effect.HandleInitializeAsync());

        // Simulates the live connection's own rebuild reaching Connected on its own, the way
        // ChatLiveConnection.ReconnectIfNeededAsync does outside of HandleInitializeAsync.
        _dispatcher.Dispatch(new ConnectionConnected());

        await TestChat.Eventually(() => recovery.RecoverCalls == 1);
    }

    public void Dispose()
    {
        _pushService.Release();
        _streamResumeService.Release();
        _effect.Dispose();
        _topicList.Dispose();
        _connectionStore.Dispose();
        _topicsStore.Dispose();
        _streamingStore.Dispose();
        _spaceStore.Dispose();
    }
}