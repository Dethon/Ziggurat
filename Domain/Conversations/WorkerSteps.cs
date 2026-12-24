using System.Text;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// A worker's run read as what a page draws inside the call that ran it (ToolCallStep.Steps): its
// reasoning and every call it made with its answer, each at its place. One reader per run, fed what the
// run streams as it streams, or a kept run's messages (Of), so a reload draws what streamed. The
// worker's words are no step: its last are the call's answer. Where the run was summarised while the
// worker was at work is said on the worker's call its round ended with (ToolCallStep.Compacted), as a
// reply's own is: streamed beside the worker's reply, and kept with the run's summary. An error the run
// went on past is said on the last call the worker had made (ErrorsAfter).
public sealed class WorkerSteps
{
    private readonly StringBuilder _reasoning = new();
    private readonly Dictionary<string, int> _placeOf = [];
    private int _next;
    private string? _lastCall;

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
                    _lastCall = call.CallId;
                    steps.Add(new WorkerStep(_next++, Tool: ToolSteps.Call(call)));
                    break;
                case FunctionResultContent result when _placeOf.TryGetValue(result.CallId, out var at):
                    steps.Add(new WorkerStep(at, Tool: ToolSteps.Result(result)));
                    break;
                case ConversationCompactedContent summarised when _placeOf.TryGetValue(summarised.CallId, out var at):
                    steps.Add(new WorkerStep(at, Tool: new ToolCallStep { CallId = summarised.CallId, Compacted = summarised.Mark }));
                    break;
                case ErrorContent { Message.Length: > 0 } error when _lastCall is not null:
                    steps.Add(new WorkerStep(
                        _placeOf[_lastCall], Tool: new ToolCallStep { CallId = _lastCall, ErrorsAfter = [error.Message] }));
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

    // compacted: where the run was summarised (ConversationCompaction.Marks), each mark by its call.
    public static IReadOnlyList<WorkerStep> Of(
        IEnumerable<ChatMessage> run, IReadOnlyDictionary<string, CompactionMark>? compacted = null)
    {
        var reader = new WorkerSteps();
        return
        [
            .. WorkerStep.Upsert(null,
                    run.Where(m => m.Role != ChatRole.User).SelectMany(m => reader.Read(m.Contents).Concat(reader.End())).ToList())
                .Select(step => step.Tool is { } call && compacted?.GetValueOrDefault(call.CallId) is { } mark
                    ? step with { Tool = call with { Compacted = mark } }
                    : step)
        ];
    }

    // A kept run by the calls that added to it: each part runs from the message a call handed the worker
    // (GetWorkerCallId) to the next, and is drawn inside that call.
    public static IReadOnlyDictionary<string, IReadOnlyList<WorkerStep>> ByCall(
        IReadOnlyList<ChatMessage> run, IReadOnlyDictionary<string, CompactionMark>? compacted = null)
    {
        int[] starts = [.. run.Index().Where(x => x.Item.Role == ChatRole.User).Select(x => x.Index), run.Count];
        return starts.Zip(starts.Skip(1), (from, to) => run.Skip(from).Take(to - from).ToList())
            .Where(part => part[0].GetWorkerCallId() is not null)
            .GroupBy(part => part[0].GetWorkerCallId()!)
            .ToDictionary(g => g.Key, g => Of(g.Last(), compacted));
    }
}