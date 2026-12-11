namespace WebChat.Client.State.AgentSettings;

// A person's pick in the picker: the open conversation's, when one is (TopicConfigEffect), and the last
// pick either way, which the next new conversation is begun on.
public record PickModel(string AgentId, string? TopicId, string Model) : IAction;

public record PickReasoningEffort(string AgentId, string? TopicId, string? Effort) : IAction;

// The last pick, per agent, kept on this device (AgentSettingsEffect): both halves at once, so a pick in a
// conversation makes the settings it is now on the last pick whole.
public record SetAgentSettings(string AgentId, AgentModelSettings Settings) : IAction;

public record AgentSettingsLoaded(string AgentId, AgentModelSettings Settings) : IAction;

public sealed class AgentSettingsStore : IDisposable
{
    private readonly Store<AgentSettingsState> _store;

    public AgentSettingsStore(Dispatcher dispatcher)
    {
        _store = new Store<AgentSettingsState>(AgentSettingsState.Initial);

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public AgentSettingsState State => _store.State;
    public IObservable<AgentSettingsState> StateObservable => _store.StateObservable;
    public void Dispose() => _store.Dispose();

    private static AgentSettingsState Reduce(AgentSettingsState state, IAction action) => action switch
    {
        SetAgentSettings a => WithEntry(state, a.AgentId, a.Settings),

        AgentSettingsLoaded a => WithEntry(state, a.AgentId, a.Settings),

        _ => state
    };

    private static AgentSettingsState WithEntry(
        AgentSettingsState state, string agentId, AgentModelSettings settings) =>
        state with { ByAgent = state.ByAgent.With(agentId, settings) };
}