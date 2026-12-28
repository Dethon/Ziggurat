using System.Text.Json.Serialization;
using Domain.Apps;
using McpServerApps.Background;

namespace McpServerApps.Checks;

public sealed record CheckReport
{
    public required string App { get; init; }

    // As a person opens it, through the proxy.
    public required string Origin { get; init; }
    public required string Path { get; init; }

    // StartedAt is later when it waited for a slot.
    public required DateTimeOffset AskedAt { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset FinishedAt { get; init; }
    public required TimeSpan Deadline { get; init; }

    // How many assertions ran at once, each in a page of its own; none where they shared the viewport's page.
    public int? Parallel { get; init; }

    // The kinds of call the check refused its page (--refuse); none where its household answered.
    public IReadOnlyList<string>? Refused { get; init; }

    // An unfinished viewport has only what it saw by then.
    public required bool DeadlineHit { get; init; }

    public IReadOnlyList<string> Unopened { get; init; } = [];
    public bool IconShown { get; init; }
    public string? Error { get; init; }
    public required IReadOnlyList<ViewportReport> Viewports { get; init; }

    // None without a script.
    public CheckScript? Background { get; init; }

    // Said by the check's exit code. What the page left uncaught fails it only where the check refused its calls, which
    // is what such a check is for: a household that answers never does.
    [JsonIgnore]
    public bool Passed =>
        !DeadlineHit && Error is null && Background is not { Passed: false }
        && Viewports.All(v => v.Error is null && v.Assertions.All(a => a.Passed) && (Refused is null || v.LeftUncaught == 0));
}

public sealed record ViewportReport
{
    // The errors and rejections the page left unhandled, which a person would have met.
    [JsonIgnore]
    public int LeftUncaught => Console.Count(c => c.Type == ConsoleEntry.Uncaught);

    public required string Name { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public string? Screenshot { get; init; }

    // None where no assertion ran, or each ran in a page of its own.
    public string? ScreenshotAfter { get; init; }

    // Whether the network went quiet within Checks:Settle before the page was shown.
    public required bool Settled { get; init; }

    // False when the deadline cut it: assertions not run are missing.
    public bool Finished { get; init; }
    public string? Error { get; init; }
    public required IReadOnlyList<ConsoleEntry> Console { get; init; }
    public required IReadOnlyList<FailedRequest> FailedRequests { get; init; }
    public required IReadOnlyList<PolicyViolation> PolicyViolations { get; init; }

    // From here to Notifications: envelope answers are the page's to handle, never failures. Writes, ask writes and
    // notifications are in the order answered, each made nowhere (a check is mocked).
    public required IReadOnlyList<RefusedRead> RefusedReads { get; init; }
    public required IReadOnlyList<FailedAsk> FailedAsks { get; init; }
    public required IReadOnlyList<AppWriteEntry> Writes { get; init; }

    // An ask that wrote nothing is not here.
    public required IReadOnlyList<CheckAskWrites> AskWrites { get; init; }
    public required IReadOnlyList<AppNotificationEntry> Notifications { get; init; }
    public string? Accessibility { get; init; }
    public required IReadOnlyList<AssertionOutcome> Assertions { get; init; }

    // The assertions the deadline cut, which have no outcome: more than one only in a parallel check.
    public IReadOnlyList<CutAssertion> Running { get; init; } = [];
}

// Type: the console's own (`error`, `log`…), or Uncaught for an error or a rejection the page left unhandled.
public sealed record ConsoleEntry(string Type, string Text, string? Location)
{
    public const string Uncaught = "uncaught";
    public const string Error = "error";

    // The most a report holds, in the order it was said: what is left out is the page's chatter before its errors,
    // since a page that logs on every row fills a report before the error that breaks it.
    public static IReadOnlyList<ConsoleEntry> Kept(IEnumerable<ConsoleEntry> said, int most) =>
    [
        .. said.Index()
            .OrderBy(entry => entry.Item.Type switch { Uncaught => 0, Error => 1, _ => 2 })
            .Take(most)
            .OrderBy(entry => entry.Index)
            .Select(entry => entry.Item)
    ];
}

// A request that failed outright (Error) or was answered 400 or worse (Status), but for a call listed as it was refused.
public sealed record FailedRequest(string Method, string Url, int? Status, string? Error);

public sealed record RefusedRead(string Operation, string? Path, string? ErrorCode, string? Message);

// Writes are mocked, never refused: a refused call is the model's to read.
public sealed record CheckAskWrites(int Status, string? Text, IReadOnlyList<AppWriteEntry> Writes);

// Reply: the reply that was no JSON; Failure: the agent's words for a failed turn (both the preview's alone).
public sealed record FailedAsk(
    int Status, string? Text, string ErrorCode, string? Message, string? Hint, string? Reply, string? Failure);

public sealed record PolicyViolation(string Directive, string? BlockedUri, string? SourceFile, int? Line, string? Sample);

public sealed record AssertionOutcome(string File, bool Passed, string Message)
{
    public TimeSpan Took { get; init; }
}

public sealed record CutAssertion(string File, TimeSpan Took);