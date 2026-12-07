using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;

namespace Domain.DTOs;

// What a worker did inside the call that ran it, said beside its parent's reply as it happens: the steps
// a page folds onto that call's own (ToolCallStep.Steps). Never the parent's content — its history keeps
// none, since the model would read a worker's calls as its own — and a channel that shows no tool calls
// is sent none.
public sealed class WorkerActivityContent(string callId, IReadOnlyList<WorkerStep> steps) : AIContent
{
    public string CallId { get; } = callId;
    public IReadOnlyList<WorkerStep> Steps { get; } = steps;
}