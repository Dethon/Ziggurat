using WebChat.Client.Models;
using WebChat.Client.State.Visits;

namespace WebChat.Client.State.UserIdentity;

public record SignedIn(SignedInPerson Person) : IAction;

// Who is signed in, asked for by a page that is not the chat — the admin area — which never sends
// Initialize: that starts the chat's live connection, which such a page has no use for.
public record LoadSignedIn : IAction;

public sealed class UserIdentityStore : IDisposable
{
    private readonly Store<UserIdentityState> _store;

    public UserIdentityStore(Dispatcher dispatcher)
    {
        _store = new Store<UserIdentityState>(UserIdentityState.Initial);

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public UserIdentityState State => _store.State;

    public IObservable<UserIdentityState> StateObservable => _store.StateObservable;

    public void Dispose() => _store.Dispose();

    private static UserIdentityState Reduce(UserIdentityState state, IAction action) => action switch
    {
        SignedIn a => state with { SignedIn = a.Person },

        // Who the device last was, until the accounts service says who it is: never over its answer.
        LastVisitRestored a when state.SignedIn is null => state with { SignedIn = a.Visit.Person },
        _ => state
    };
}