using Domain.DTOs.Metrics;

namespace Dashboard.Client.State.Tools;

// One tool's failures of one kind: how many there were, how many the model followed with that tool again shortly
// after in the same turn, and how many of those calls worked. Kinds with a hint stand apart from those without, so
// whether a hint helps can be read.
public sealed record ToolRecovery(string ToolName, FailedToolCall Failure, int Failed, int Retried, int Worked);

public static class ToolRecoveries
{
    // The most frequent first. A failure with no code is left out: one kept before failures had them, which nothing
    // here ever follows, or one no envelope came with.
    public static IReadOnlyList<ToolRecovery> Of(IEnumerable<ToolCallEvent> events)
    {
        var calls = events.ToList();
        var retries = calls.Where(call => call.RetryOf is not null).ToLookup(call => (call.ToolName, call.RetryOf!));
        return
        [
            .. calls.Where(call => call is { Success: false, ErrorCode: not null })
                .GroupBy(call => (call.ToolName, Failure: new FailedToolCall(call.ErrorCode, call.Hinted)))
                .Select(kind => new ToolRecovery(kind.Key.ToolName, kind.Key.Failure, kind.Count(),
                    retries[kind.Key].Count(), retries[kind.Key].Count(call => call.Success)))
                .OrderByDescending(kind => kind.Failed)
                .ThenBy(kind => kind.ToolName, StringComparer.Ordinal)
                .ThenBy(kind => kind.Failure.ErrorCode, StringComparer.Ordinal)
                .ThenByDescending(kind => kind.Failure.Hinted)
        ];
    }
}