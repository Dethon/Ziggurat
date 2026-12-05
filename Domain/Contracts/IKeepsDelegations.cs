using Domain.DTOs.Channel;

namespace Domain.Contracts;

// A connection to a server that may keep delegations (a schedule's, a watch's), asked which
// workspaces they name: a fire works in the workspace its delegation names, so that workspace
// outlives the conversation it was written in.
public interface IKeepsDelegations
{
    // Empty where the server keeps none. Null where it could not be asked — not connected, or it
    // refused — which is never "none": whoever asks keeps everything on that.
    Task<IReadOnlyList<ConversationRef>?> NamedWorkspacesAsync(CancellationToken ct);
}