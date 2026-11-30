using Domain.Tools;

namespace Infrastructure.Agents.Mcp;

// What a call over a server's tunnel came to: the answer, or why there is none.
internal readonly record struct Sent<T>(T? Answer, ToolErrorResult? Away);

// The way to one server a session reached, as its endpoint says it stands (McpServerEndpoint): `offline`
// is cancelled when the tunnel it is bound to closes, and `reconnected` says whether the server has
// opened a newer one since; `opening` is that tunnel, whose connection may drop and be carried on
// meanwhile. A server not on a tunnel never goes offline this way: it has none of them.
//
// The model's own tools (QualifiedMcpTool) and the mounts (McpFileSystemBackend) both call through it,
// so a call is waited on, given up and explained one way. What it says is only what is known: a call
// made after the tunnel closed was not sent, and one the tunnel closed under may have done anything.
//
// A call made while the tunnel is paused waits here, before anything of it is written: stopped, or
// with the tunnel closed, it is then certain that nothing was sent. One on its way when the connection
// drops waits inside the tunnel instead, and nobody can say how far it got.
internal sealed record ServerLink(
    CancellationToken Offline = default, Func<bool>? Reconnected = null, ITunnelOpening? Opening = null)
{
    public static ServerLink To(McpServerEndpoint endpoint) =>
        new(endpoint.Offline, endpoint.Reconnected, endpoint.Opening);

    // A subject that opens a sentence, as it reads inside one. A server's own name is always lowercase.
    private static string Within(string subject) => char.ToLowerInvariant(subject[0]) + subject[1..];

    private const string CannotRetry = "You cannot retry it yourself after this reply, so do not promise to.";

    // `subject` names the server as the model knows it, and `changes` is whether the call can change
    // something, so that its outcome is worth checking before anybody repeats it.
    //
    // The call waits on the tunnel as well as on the turn: a tunnel that closes under a call ends it
    // whether or not anything the transport reads notices first. A turn's own cancellation, and every
    // failure while the tunnel stays open, is the caller's to handle.
    public async Task<Sent<T>> SendAsync<T>(
        string subject, bool changes, Func<CancellationToken, Task<T>> send, CancellationToken ct)
    {
        if (Offline.IsCancellationRequested || (Opening is { } opening && !await opening.ConnectedAsync(ct)))
        {
            return new Sent<T>(default, NotSent(subject));
        }

        using var call = CancellationTokenSource.CreateLinkedTokenSource(ct, Offline);
        try
        {
            return new Sent<T>(await send(call.Token), null);
        }
        catch (Exception) when (Offline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new Sent<T>(default, Lost(subject, "went offline: its tunnel closed", changes));
        }
    }

    // The server is not answering, nothing it did is known to have landed or not, and it is the user's
    // machine to switch back on. Its tools stay listed for the rest of this turn and give the same
    // answer; the next turn goes without them and names the server as offline.
    public static ToolErrorResult Lost(string subject, string how, bool changes) =>
        CapabilityError.For(
            CapabilityState.Unavailable,
            $"{subject} {how} while the call was in flight, so whether it did anything is unknown",
            $"Tell the user {Within(subject)} is offline. Its tools come back on a later turn once it reconnects; "
            + "calling them again this turn gets the same answer. "
            + (changes ? "It may have been done: check what it did before doing it again. " : "")
            + CannotRetry);

    // A request no connection could be made for: it never left, whatever it asked.
    public static ToolErrorResult Unreachable(string subject, string why) =>
        CapabilityError.For(
            CapabilityState.Unavailable,
            $"{subject} could not be reached, so the call was not sent and nothing was done: {why}",
            $"Tell the user {Within(subject)} is unreachable; calling it again this turn gets the same answer. " + CannotRetry);

    // The tunnel had closed before the call: nothing was sent. A turn that waited — on an approval,
    // say — across the server reconnecting finds it back, on a connection this turn cannot use (its
    // tools are its opening's, ADR 0012), and is told so: Jonas otherwise told the person the server
    // was down and promised to retry by itself (pass 19, 0 of 7 replies right before, 12 of 12 after).
    private ToolErrorResult NotSent(string subject) =>
        Reconnected?.Invoke() == true
            ? CapabilityError.For(
                CapabilityState.Unavailable,
                $"{subject} reconnected after this turn began, on a new connection this turn cannot use, so this call was not sent and nothing was done",
                $"Tell the user this was not done because {Within(subject)} reconnected meanwhile, and that it works if they ask again. "
                + CannotRetry)
            : CapabilityError.For(
                CapabilityState.Unavailable,
                $"{subject} is offline: its tunnel closed before this call, so the call was not sent and nothing was done",
                $"Tell the user {Within(subject)} is offline and this was not done. Its tools come back on a later turn once it reconnects; "
                + "calling them again this turn gets the same answer. " + CannotRetry);
}