using Dashboard.Client.State.Tools;
using Domain.DTOs.Metrics;
using Shouldly;

namespace Tests.Unit.Dashboard.Client.Metrics;

// What became of each kind of failure: how often the model tried that tool again, and how often it then worked.
public class ToolRecoveriesTests
{
    [Fact]
    public void EachKindOfFailure_IsCounted_WithTheRetriesThatFollowedAndThoseThatWorked()
    {
        var hinted = new FailedToolCall("not_found", true);
        ToolCallEvent[] events =
        [
            Failed("read", hinted), Failed("read", hinted), Failed("read", hinted, retryOf: hinted), Worked("read", retryOf: hinted),
            Failed("read", new FailedToolCall("not_found", false)), Worked("read"),
            Failed("edit", new FailedToolCall("invalid_argument", false)), Worked("edit", retryOf: new FailedToolCall("invalid_argument", false))
        ];

        ToolRecoveries.Of(events).ShouldBe(
        [
            new ToolRecovery("read", hinted, Failed: 3, Retried: 2, Worked: 1),
            new ToolRecovery("edit", new FailedToolCall("invalid_argument", false), Failed: 1, Retried: 1, Worked: 1),
            new ToolRecovery("read", new FailedToolCall("not_found", false), Failed: 1, Retried: 0, Worked: 0)
        ]);
    }

    // Kept before a failure had a code, or answered by a server that gave none: nothing would ever follow it here.
    [Fact]
    public void AFailureWithNoCode_IsLeftOut() =>
        ToolRecoveries.Of([Failed("read", new FailedToolCall(null, false))]).ShouldBeEmpty();

    private static ToolCallEvent Failed(string tool, FailedToolCall how, FailedToolCall? retryOf = null) =>
        new() { ToolName = tool, DurationMs = 1, Success = false, ErrorCode = how.ErrorCode, Hinted = how.Hinted, RetryOf = retryOf };

    private static ToolCallEvent Worked(string tool, FailedToolCall? retryOf = null) =>
        new() { ToolName = tool, DurationMs = 1, Success = true, RetryOf = retryOf };
}