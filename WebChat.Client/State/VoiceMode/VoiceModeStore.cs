namespace WebChat.Client.State.VoiceMode;

public enum VoiceModePhase
{
    Off,

    // The microphone is being asked for.
    Starting,

    // The microphone is streaming to the hub, which decides when the person has stopped.
    Listening,

    // The words are being read, or the turn is with the agent.
    Thinking,

    // The reply is being said. The microphone is shut: there is no talking over it.
    Speaking
}

public sealed record VoiceModeState(VoiceModePhase Phase = VoiceModePhase.Off)
{
    public bool IsOn => Phase != VoiceModePhase.Off;
}

// The voice button: on from off, off from anything else.
public record ToggleVoiceMode : IAction;

public record VoiceModeChanged(VoiceModePhase Phase) : IAction;

public sealed class VoiceModeStore : IDisposable
{
    private readonly Store<VoiceModeState> _store;

    public VoiceModeStore(Dispatcher dispatcher)
    {
        _store = new Store<VoiceModeState>(new VoiceModeState());

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public VoiceModeState State => _store.State;

    public IObservable<VoiceModeState> StateObservable => _store.StateObservable;

    public void Dispose() => _store.Dispose();

    private static VoiceModeState Reduce(VoiceModeState state, IAction action) => action switch
    {
        VoiceModeChanged changed => state with { Phase = changed.Phase },
        _ => state
    };
}