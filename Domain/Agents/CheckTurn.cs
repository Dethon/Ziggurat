using System.Collections.Concurrent;
using Domain.Apps;
using Microsoft.Extensions.AI;

namespace Domain.Agents;

// A check's app turn: a built app's ask made during `./check`, which presses every button its page has, so
// what its model writes through the file tools — a create, an edit, a remove, a move, a copy, an action run —
// is judged as the real call would be and made nowhere (MockedWrite), and kept here to be sent back on the
// turn's reply. Made by the conversation group for a message admitted on a check's call token alone
// (AppTurns.IsChecks), never from anything the message says of itself; it rides the turn's own run options
// down to the tool loop's chat options and from there onto each call's own arguments (ToolApprovalChatClient),
// where the file tools find it. Never an ambient: no other turn, and no worker, ever sees it.
public sealed class CheckTurn
{
    public const string OptionsKey = "CheckTurn";

    public const string ContextKey = "CheckTurn";

    private readonly ConcurrentQueue<AppAskWrite> _mocked = new();

    public static CheckTurn? Of(ChatOptions? options) =>
        options?.AdditionalProperties?.GetValueOrDefault(OptionsKey) as CheckTurn;

    public static CheckTurn? Of(AIFunctionArguments? arguments) =>
        arguments?.Context?.TryGetValue(ContextKey, out var check) == true ? check as CheckTurn : null;

    public void Mocked(AppAskWrite write) => _mocked.Enqueue(write);

    // What was mocked since the last ask, in the order the calls made it: each is handed out once.
    public IReadOnlyList<AppAskWrite> Drain()
    {
        var drained = new List<AppAskWrite>();
        while (_mocked.TryDequeue(out var write))
        {
            drained.Add(write);
        }

        return drained;
    }
}