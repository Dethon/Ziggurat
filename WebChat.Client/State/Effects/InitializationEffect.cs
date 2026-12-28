using Domain.DTOs.Channel;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

public sealed class InitializationEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly ConnectionStore _connectionStore;
    private readonly IChatLiveConnection _liveConnection;
    private readonly IAgentService _agentService;
    private readonly ITopicService _topicService;
    private readonly IConfigService _configService;
    private readonly ILocalStorageService _localStorage;
    private readonly IStreamResumeService _streamResumeService;
    private readonly IPushSubscriptionService _pushNotificationService;
    private readonly SpaceStore _spaceStore;
    private readonly TopicListReader _topicList;
    private readonly TopicStreams _topicStreams;
    private readonly ILaunchLink _launch;
    private readonly LastVisitEffect _lastVisit;
    private readonly ILogger<InitializationEffect> _logger;
    private readonly IDisposable _initializeRegistration;
    private readonly IDisposable _setAgentsRegistration;
    private readonly IDisposable _agentsUpdatedRegistration;
    private readonly IDisposable _becameLiveAgainSubscription;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _disposal = new();
    private Task _drawing = Task.CompletedTask;
    private int _awaitingAgentCatalog;
    private int _awaitingFirstConnect;

    public InitializationEffect(
        Dispatcher dispatcher,
        ConnectionStore connectionStore,
        IChatLiveConnection liveConnection,
        IAgentService agentService,
        ITopicService topicService,
        IConfigService configService,
        ILocalStorageService localStorage,
        IStreamResumeService streamResumeService,
        IPushSubscriptionService pushNotificationService,
        SpaceStore spaceStore,
        TopicListReader topicList,
        TopicStreams topicStreams,
        ILaunchLink launch,
        LastVisitEffect lastVisit,
        ILogger<InitializationEffect> logger,
        TimeProvider timeProvider)
    {
        _launch = launch;
        _lastVisit = lastVisit;
        _topicList = topicList;
        _topicStreams = topicStreams;
        _timeProvider = timeProvider;
        _dispatcher = dispatcher;
        _connectionStore = connectionStore;
        _liveConnection = liveConnection;
        _agentService = agentService;
        _topicService = topicService;
        _configService = configService;
        _localStorage = localStorage;
        _streamResumeService = streamResumeService;
        _pushNotificationService = pushNotificationService;
        _spaceStore = spaceStore;
        _logger = logger;

        _initializeRegistration = dispatcher.RegisterHandler<Initialize>(
            _ => HandleInitializeAsync().LogFaults(_logger, nameof(Initialize)));
        _setAgentsRegistration = dispatcher.RegisterHandler<SetAgents>(
            action => HandleAgentCatalogArrivedAsync(action.Agents).LogFaults(_logger, nameof(SetAgents)));
        _agentsUpdatedRegistration = dispatcher.RegisterHandler<AgentsUpdated>(
            _ => RefetchAgentCatalogAsync().LogFaults(_logger, nameof(AgentsUpdated)));

        // Nothing else retries a not-live catalog fetch on its own: an AgentsUpdated push (the
        // agent re-registering) is one way it completes, and the next connection epoch is the
        // other — the client's own retry, not dependent on the agent process doing anything.
        _becameLiveAgainSubscription = connectionStore.BecameLiveAgain.Subscribe(
            _ => RetryAgentCatalogIfAwaitingAsync().LogFaults(_logger, nameof(ConnectionStore.BecameLiveAgain)));
    }

    // How long the device is given to be read before the hub is asked without it: a browser's storage has been
    // known to hang as the app starts, and the hub alone can load the page.
    public static readonly TimeSpan LongestDraw = TimeSpan.FromSeconds(5);

    public async Task HandleInitializeAsync()
    {
        // Read while the connection is made: neither waits for the other.
        _drawing = _lastVisit.RestoreAsync();
        _drawing.LogFaults(_logger, "the last visit");

        // Armed before the call: this connect's own inline steps below already do what session
        // recovery exists to do, so its epoch must not trigger recovery too. A connect that
        // never reaches Connected disarms it, so whichever epoch a later rebuild produces is
        // not mistaken for this one and recovery runs for it instead.
        _connectionStore.ArmInlineInitialConnect();
        try
        {
            await _liveConnection.ConnectAsync();
        }
        catch
        {
            _connectionStore.DisarmInlineInitialConnect();
            // The connection keeps trying by itself, and whichever epoch makes it live first is this
            // page's first: everything below is owed to it.
            Volatile.Write(ref _awaitingFirstConnect, 1);
            throw;
        }

        await InitializeConnectedAskingAgainAsync();
    }

    // How long a first load waits before asking again a hub that answered but could not read the
    // household; each wait doubles, up to MaxRetryDelay.
    public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    // The hub answered, so the connection is live and no new epoch will come to finish this load; but
    // it could not read the household just then (HubException: the accounts service slow, a session
    // check refused for a moment). Without asking again the page stayed "Connected" with no agent and
    // no topic until a reload. Every step it repeats is one a load may do twice.
    private async Task InitializeConnectedAskingAgainAsync()
    {
        // The last visit is drawn before the hub is asked anything: an answer ahead of it kept it from being
        // drawn at all, and the conversation the page was reloaded on gave way to an empty screen until the
        // hub's list came. What is drawn also names the space to join, which is then asked with the rest.
        await _drawing.WaitAsync(LongestDraw, _timeProvider)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);

        var delay = FirstRetryDelay;
        while (true)
        {
            try
            {
                await InitializeConnectedAsync();
                return;
            }
            catch (HubException refused) when (!_disposal.IsCancellationRequested)
            {
                _logger.LogWarning(refused, "The first load could not read the household; asking again in {Delay}", delay);
            }

            await Task.Delay(delay, _timeProvider, _disposal.Token);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }

    // Everything a first load does once it is connected, whether that was its own connect or, after
    // that failed, the first epoch the connection reached by itself.
    private async Task InitializeConnectedAsync()
    {
        // Nothing to say about who this is: the hub took the person from the proxy's headers as
        // the connection arrived, so everything below may be asked at once.

        // Validate and join space (must happen before push subscribe so space context is set). The
        // household's spaces are the hub's to say; a slug that is none of them opens the household's
        // first space instead. The agents are the household's whichever space it is, so they are asked for
        // with it.
        var joining = PageSpace.JoinAsync(_topicService, _spaceStore, _dispatcher);
        var asking = _agentService.GetAgentsAsync();
        await Task.WhenAll(joining, asking);

        // Best-effort, network/browser-dependent — must not gate the rest of init
        // (agent list, topics). Push subscription still runs after space join so the
        // server can associate it with the space context. A slow pushManager.subscribe()
        // previously stalled the agent list ~30s by being awaited here.
        SubscribePushAsync().LogFaults(_logger, "push subscription");

        var catalog = await asking;
        if (!catalog.IsLive)
        {
            // Nothing else retries this fetch on its own: an AgentsUpdated push (the agent
            // re-registering) or the next connection epoch (BecameLiveAgain, below) completes
            // the initialization this load could not.
            Volatile.Write(ref _awaitingAgentCatalog, 1);
            return;
        }

        _dispatcher.Dispatch(new SetAgents(catalog.Value!));
        await SelectAgentAndLoadTopicsAsync(catalog.Value!);
    }

    // A catalog arriving after a first load that could not fetch it. The reducer has already stored
    // the agents; what first load never got to do — pick the agent and load its topics — happens
    // here, exactly once.
    private async Task HandleAgentCatalogArrivedAsync(IReadOnlyList<AgentCatalogEntry> agents)
    {
        if (agents.Count == 0 || !ClaimAgentCatalog())
        {
            return;
        }

        await SelectAgentAndLoadTopicsAsync(agents);
    }

    // The client's own retry for a not-live first load: becoming live again is not dependent
    // on the agent process re-registering, so this fires whether or not that ever happens. A
    // retry that also answers not live leaves the flag set for the epoch after this one.
    private async Task RetryAgentCatalogIfAwaitingAsync()
    {
        if (Interlocked.Exchange(ref _awaitingFirstConnect, 0) == 1)
        {
            await InitializeConnectedAskingAgainAsync();
            return;
        }

        if (Volatile.Read(ref _awaitingAgentCatalog) == 0)
        {
            return;
        }

        var catalog = await _agentService.GetAgentsAsync();

        // The same reconnect also carries the agent's re-registration broadcast, so the catalog
        // may have arrived that way while this fetch was in flight. Claiming after the await is
        // what keeps the two from both completing initialization — the second run would fetch
        // every topic again and re-select the agent, dropping the conversation on screen.
        if (!catalog.IsLive || !ClaimAgentCatalog())
        {
            return;
        }

        _dispatcher.Dispatch(new SetAgents(catalog.Value!));
        await SelectAgentAndLoadTopicsAsync(catalog.Value!);
    }

    // The agent registered again: this household's agents are asked for afresh, and their arrival is
    // a SetAgents like any other, so it also finishes a first load that could not fetch them.
    private async Task RefetchAgentCatalogAsync()
    {
        if (await _agentService.GetAgentsAsync() is { IsLive: true, Value: { } agents })
        {
            _dispatcher.Dispatch(new SetAgents(agents));
        }
    }

    // The deferred completion is owed exactly once, to whichever path gets here first.
    private bool ClaimAgentCatalog() => Interlocked.Exchange(ref _awaitingAgentCatalog, 0) == 1;

    // The space switcher's list is asked last, however the first load ends: the hub answers a connection's
    // calls one at a time, and that ask waits on the apps server, so it never stands in front of the chat's
    // own first calls.
    private async Task SelectAgentAndLoadTopicsAsync(IReadOnlyList<AgentCatalogEntry> agents)
    {
        try
        {
            await SelectAgentAndLoadFirstPageAsync(agents);
        }
        finally
        {
            _dispatcher.Dispatch(new LoadSwitcher());
            // After the switcher's: this one waits on the household's voice server.
            _dispatcher.Dispatch(new LoadSpeechAvailability());
        }
    }

    private async Task SelectAgentAndLoadFirstPageAsync(IReadOnlyList<AgentCatalogEntry> agents)
    {
        if (agents.Count == 0)
        {
            return;
        }

        // Not remembered: what the space opened on is the person's pick only once they pick it, so a
        // default the household changes later still reaches them. An address naming a conversation
        // (a notification tapped) opens on that conversation's agent, whose list holds it.
        var agentToSelect = agents.FirstOrDefault(a => a.Id == _launch.Topic?.AgentId)
                            ?? await SpaceAgent.ChooseAsync(_localStorage, agents, _spaceStore.State);
        _dispatcher.Dispatch(new SelectAgent(agentToSelect.Id, Picked: false));

        // Whichever list is on screen by now: a page drawn from its last visit can have been turned to the
        // archive, a search or another person's before the hub answered anything.
        await _topicList.ReadFromTopAsync();

        // The device's copy may show one the page does not say.
        TopicPageStreams.ResumeAwaitingTheirWire(_topicStreams, _streamResumeService, _logger);
    }

    private async Task SubscribePushAsync()
    {
        try
        {
            var config = await _configService.GetConfigAsync();
            if (!string.IsNullOrEmpty(config.VapidPublicKey))
            {
                await _pushNotificationService.RequestAndSubscribeAsync(config.VapidPublicKey);
            }
        }
        catch
        {
            // Push subscription is best-effort — don't block the app
        }
    }


    public void Dispose()
    {
        _disposal.Cancel();
        _initializeRegistration.Dispose();
        _setAgentsRegistration.Dispose();
        _agentsUpdatedRegistration.Dispose();
        _becameLiveAgainSubscription.Dispose();
    }
}