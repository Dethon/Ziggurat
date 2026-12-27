namespace Domain.Contracts;

// A connection to a server that may keep objects which fire later (a schedule, a watch), asked for the
// list its delegation store answers: which workspaces their delegations name, and which agents they
// fire at, are both read off it.
public interface IKeepsDelegations
{
    // Empty where the server keeps none. Null where it could not be asked — not connected, or it
    // refused — which is never "none": whoever asks keeps everything on that.
    Task<IReadOnlyList<StoredDelegation>?> KeptAsync(CancellationToken ct);
}