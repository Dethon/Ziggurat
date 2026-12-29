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
    private readonly SpaceStore _spaceStore;
    private readonly TopicListReader _list;
    private readonly ILogger<AgentSelectionEffect> _logger;
    private readonly IDisposable _selectAgentRegistration;
    private readonly IDisposable _setAgentsRegistration;
    private readonly IDisposable _spaceValidatedRegistration;
    private readonly TopicsStore _topicsStore;
    private string? _previousAgentId;

    public AgentSelectionEffect(
        TopicsStore topicsStore,
        Dispatcher dispatcher,
        IChatSessionService sessionService,
        ILocalStorageService localStorage,
        SpaceStore spaceStore,
        TopicListReader list,
        ILogger<AgentSelectionEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _sessionService = sessionService;
        _localStorage = localStorage;
        _spaceStore = spaceStore;
        _list = list;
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
        // the household removed are listed only for a page that has joined the default one. A page still on its
        // way by now was read after the join, since the hub answers a connection's calls one at a time.
        await _list.ReadFromTopAsync();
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

        _sessionService.ClearSessions();
        if (picked)
        {
            await _localStorage.SetAsync(SpaceAgent.PickKeyOf(_spaceStore.State.CurrentSlug), agentId ?? "");
        }

        // The household has no agent left: no list to read, and none of the old one's to go on showing.
        if (_topicsStore.State.SelectedAgentId is null)
        {
            _dispatcher.Dispatch(new TopicsLoaded([]));
            return;
        }

        await _list.ReadFromTopAsync();
    }

    public void Dispose()
    {
        _selectAgentRegistration.Dispose();
        _setAgentsRegistration.Dispose();
        _spaceValidatedRegistration.Dispose();
    }
}