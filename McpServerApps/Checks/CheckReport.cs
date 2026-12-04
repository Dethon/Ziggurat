using Domain.Apps;
using McpServerApps.Background;

namespace McpServerApps.Checks;

public sealed record CheckReport
{
    public required string App { get; init; }

    // The preview's address as a person opens it, through the proxy.
    public required string Origin { get; init; }
    public required string Path { get; init; }

    // When the check was asked for; it started later when it waited for a slot.
    public required DateTimeOffset AskedAt { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset FinishedAt { get; init; }
    public required TimeSpan Deadline { get; init; }

    // Stopped there: a viewport the check did not finish has only what it saw by then, or none.
    public required bool DeadlineHit { get; init; }

    // The viewports asked for that the deadline left unopened, and whether the icon was drawn.
    public IReadOnlyList<string> Unopened { get; init; } = [];
    public bool IconShown { get; init; }
    public string? Error { get; init; }
    public required IReadOnlyList<ViewportReport> Viewports { get; init; }

    // Its background script's two runs; none where it has no script.
    public CheckScript? Background { get; init; }
}

public sealed record ViewportReport
{
    public required string Name { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public string? Screenshot { get; init; }

    // The page once its assertions ran, where they drove it; none where none ran.
    public string? ScreenshotAfter { get; init; }

    // Whether the network went quiet within Checks:Settle before the page was shown.
    public required bool Settled { get; init; }

    // Whether everything was asked of it before the deadline: assertions not run are missing.
    public bool Finished { get; init; }
    public string? Error { get; init; }
    public required IReadOnlyList<ConsoleEntry> Console { get; init; }
    public required IReadOnlyList<FailedRequest> FailedRequests { get; init; }
    public required IReadOnlyList<PolicyViolation> PolicyViolations { get; init; }

    // From here to Notifications: anything answered with the tools' envelope is the page's to handle, so none is a
    // failure. Writes, ask writes and notifications are in the order answered, each made nowhere (a check is mocked).
    public required IReadOnlyList<RefusedRead> RefusedReads { get; init; }
    public required IReadOnlyList<FailedAsk> FailedAsks { get; init; }
    public required IReadOnlyList<AppWriteEntry> Writes { get; init; }

    // An ask that wrote nothing is not here.
    public required IReadOnlyList<CheckAskWrites> AskWrites { get; init; }
    public required IReadOnlyList<AppNotificationEntry> Notifications { get; init; }
    public string? Accessibility { get; init; }
    public required IReadOnlyList<AssertionOutcome> Assertions { get; init; }
}

public sealed record ConsoleEntry(string Type, string Text, string? Location);

// A request that failed outright (Error) or was answered 400 or worse (Status), but for a refused read.
public sealed record FailedRequest(string Method, string Url, int? Status, string? Error);

public sealed record RefusedRead(string Operation, string? Path, string? ErrorCode, string? Message);

// Text is what it asked, when it asked in JSON. Writes are Mocked, never refused: a refused call is the model's
// to read.
public sealed record CheckAskWrites(int Status, string? Text, IReadOnlyList<AppWriteEntry> Writes);

// An ask answered with the tools' envelope. On the preview, Reply is the reply that was no JSON and Failure the
// agent's own words for a turn it failed.
public sealed record FailedAsk(
    int Status, string? Text, string ErrorCode, string? Message, string? Hint, string? Reply, string? Failure);

public sealed record PolicyViolation(string Directive, string? BlockedUri, string? SourceFile, int? Line, string? Sample);

public sealed record AssertionOutcome(string File, bool Passed, string Message);