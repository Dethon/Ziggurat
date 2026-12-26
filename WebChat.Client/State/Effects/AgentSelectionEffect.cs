using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

public sealed class AgentSelectionEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly IChatSessionService _sessionService;
    private readonly ILocalStorageService _localStorage;
    private readonly ITopicService _topicService;
    private readonly IStreamResumeService _streamResumeService;
    private readonly SpaceStore _spaceStore;
    private readonly ILogger<AgentSelectionEffect> _logger;
    private readonly IDisposable _selectAgentRegistration;
    private readonly IDisposable _setAgentsRegistration;
    private readonly IDisposable _spaceValidatedRegistration;
    private readonly IDisposable _reloadTopicsRegistration;
    private readonly TopicsStore _topicsStore;
    private string? _previousAgentId;

    public AgentSelectionEffect(
        TopicsStore topicsStore,
        Dispatcher dispatcher,
        IChatSessionService sessionService,
        ILocalStorageService localStorage,
        ITopicService topicService,
        IStreamResumeService streamResumeService,
        SpaceStore spaceStore,
        ILogger<AgentSelectionEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _sessionService = sessionService;
        _localStorage = localStorage;
        _topicService = topicService;
        _streamResumeService = streamResumeService;
        _spaceStore = spaceStore;
        _logger = logger;

        // Both registrations read the selection after the stores have reduced, which is safe
        // because stores are constructed before effects. SetAgents is registered as well as
        // SelectAgent because the topics reducer clears the selected agent when a refreshed
        // catalog no longer contains it, and the hub dispatches SetAgents whenever the agent
        // re-registers its catalog.
        _selectAgentRegistration = dispatcher.RegisterHandler<SelectAgent>(
            action => HandleAgentChangedAsync(topicsStore.State.SelectedAgentId, action.Picked)
                .LogFaults(_logger, nameof(SelectAgent)));
        _setAgentsRegistration = dispatcher.RegisterHandler<SetAgents>(
            _ => HandleAgentChangedAsync(topicsStore.State.SelectedAgentId)
                .LogFaults(_logger, nameof(SetAgents)));

        _spaceValidatedRegistration = dispatcher.RegisterHandler<SpaceValidated>(
            action => HandleSpaceJoinedAsync(action.Rejoined).LogFaults(_logger, nameof(SpaceValidated)));
        _reloadTopicsRegistration = dispatcher.RegisterHandler<ReloadTopics>(
            _ => LoadListAsync().LogFaults(_logger, nameof(ReloadTopics)));
    }

    private async Task HandleSpaceJoinedAsync(bool rejoined)
    {
        // Until the hub has said which agents there are this is first load's to do, whatever the last
        // visit drew meanwhile.
        if (_previousAgentId is null)
        {
            return;
        }

        // A space opened mid-session opens on its own agent, as first load opens the first space on its own.
        if (!rejoined)
        {
            var agent = await SpaceAgent.ChooseAsync(_localStorage, _topicsStore.State.Agents, _spaceStore.State);
            if (agent.Id != _topicsStore.State.SelectedAgentId)
            {
                _dispatcher.Dispatch(new SelectAgent(agent.Id, Picked: false));
                return;
            }
        }

        // The same agent in another space is another list of conversations. In the space rejoined it is the
        // same list, read by the catch-up before the hub knew the page was back in it: the topics of a space
        // the household removed are listed only for a page that has joined the default one.
        await LoadListAsync();
    }

    public async Task HandleAgentChangedAsync(string? agentId, bool picked = true)
    {
        var previousAgentId = _previousAgentId;
        _previousAgentId = agentId;

        // The first selection belongs to first load, which InitializationEffect already loads
        // topics for; without this guard first load fetches every topic twice.
        if (previousAgentId is null || agentId == previousAgentId)
        {
            return;
        }

        _sessionService.ClearSession();
        if (picked)
        {
            await _localStorage.SetAsync(SpaceAgent.PickKeyOf(_spaceStore.State.CurrentSlug), agentId ?? "");
        }

        await LoadListAsync();
    }

    // The list the state says is showing, from the top: an agent and a space just opened start on their ordinary
    // one, and what an access change reads again is what the person is reading, the archive or a search too.
    private async Task LoadListAsync()
    {
        if (CurrentRange() is not { } range)
        {
            _dispatcher.Dispatch(new TopicsLoaded([]));
            return;
        }

        var asked = _topicsStore.State.Removals;
        var firstPage = await range.FetchPageAsync(_topicService, cursor: null);

        // Not live is not an empty list. Storing it as one is what empties the sidebar when a
        // resuming phone switches agents mid-rebuild; the epoch reloads it a moment later. A page
        // asked for a list the person has since left is another list's.
        if (!firstPage.IsLive || range != CurrentRange())
        {
            return;
        }

        var topics = _topicsStore.State.Removals.LeaveOf(firstPage.Value!, asked);
        _dispatcher.Dispatch(new TopicsLoaded(topics, firstPage.Value!.NextCursor));

        // Switching agent costs a page of rows and nothing per conversation. A transcript is
        // fetched when its conversation is opened, and the page says which of its replies are
        // in flight rather than being asked about each in turn.
        TopicPageStreams.ResumeReported(topics, firstPage.Value.LiveTopicIds, _streamResumeService, _logger);
    }

    private TopicRange? CurrentRange() => TopicRange.Of(_topicsStore.State, _spaceStore.State.CurrentSlug);

    public void Dispose()
    {
        _selectAgentRegistration.Dispose();
        _setAgentsRegistration.Dispose();
        _spaceValidatedRegistration.Dispose();
        _reloadTopicsRegistration.Dispose();
    }
}