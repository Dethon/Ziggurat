using Domain.DTOs;
using Domain.DTOs.WebChat;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Domain.Tools.SubAgents;

// The call a worker runs inside, as that call's own arguments carry it: the call's id, and where what the
// worker does is said while it runs — its parent's reply, which is waiting on the call. Null where nothing
// reads a reply as it is written (a run that is not streamed); the worker runs the same and says nothing.
public sealed class WorkerActivity(string callId, Action<AgentResponseUpdate>? say)
{
    public const string ContextKey = "WorkerActivity";

    public string CallId { get; } = callId;

    public static WorkerActivity? Of(AIFunctionArguments? arguments) =>
        arguments?.Context?.TryGetValue(ContextKey, out var activity) == true ? activity as WorkerActivity : null;

    public static WorkerActivity For(string callId, ChatOptions? options) =>
        new(callId, BesideReplyContent.FeedOf(options));

    public void Say(IReadOnlyList<WorkerStep> steps)
    {
        if (steps.Count > 0)
        {
            say?.Invoke(new AgentResponseUpdate { Contents = [new WorkerActivityContent(CallId, steps)] });
        }
    }
}