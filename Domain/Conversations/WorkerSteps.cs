using System.Text;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// A worker's run read as what a page draws inside the call that ran it (ToolCallStep.Steps): its
// reasoning and every call it made with its answer, each at its place. One reader per run, fed what the
// run streams as it streams, or a kept run's messages (Of), so a reload draws what streamed. The
// worker's words are no step: its last are the call's answer.
public sealed class WorkerSteps
{
    private readonly StringBuilder _reasoning = new();
    private readonly Dictionary<string, int> _placeOf = [];
    private int _next;

    // The steps these parts begin or move on. Reasoning arrives a token at a time and is one step once
    // the worker moves on from it, so a page is sent a thought once and whole.
    public IReadOnlyList<WorkerStep> Read(IEnumerable<AIContent> contents)
    {
        List<WorkerStep> steps = [];
        // A loop: each part is read against what the parts before it left.
        foreach (var content in contents)
        {
            switch (content)
            {
                case TextReasoningContent reasoning:
                    _reasoning.Append(reasoning.Text);
                    break;
                case FunctionCallContent call:
                    steps.AddRange(End());
                    _placeOf[call.CallId] = _next;
                    steps.Add(new WorkerStep(_next++, Tool: ToolSteps.Call(call)));
                    break;
                case FunctionResultContent result when _placeOf.TryGetValue(result.CallId, out var at):
                    steps.Add(new WorkerStep(at, Tool: ToolSteps.Result(result)));
                    break;
                case TextContent { Text.Length: > 0 }:
                    steps.AddRange(End());
                    break;
            }
        }

        return steps;
    }

    // The reasoning the worker has not moved on from, as the step it is: read at the run's end, where a
    // run cut short leaves one.
    public IReadOnlyList<WorkerStep> End()
    {
        var text = _reasoning.ToString();
        _reasoning.Clear();
        return string.IsNullOrWhiteSpace(text) ? [] : [new WorkerStep(_next++, Reasoning: ToolSteps.Reasoning(text))];
    }

    public static IReadOnlyList<WorkerStep> Of(IEnumerable<ChatMessage> run)
    {
        var reader = new WorkerSteps();
        return WorkerStep.Upsert(null,
            run.Where(m => m.Role != ChatRole.User).SelectMany(m => reader.Read(m.Contents).Concat(reader.End())).ToList());
    }
}