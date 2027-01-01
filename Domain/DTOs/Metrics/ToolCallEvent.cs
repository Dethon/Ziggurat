namespace Domain.DTOs.Metrics;

public record ToolCallEvent : MetricEvent
{
    public required string ToolName { get; init; }
    public required long DurationMs { get; init; }
    public required bool Success { get; init; }

    // What a failure said. None where the call was about what is its person's alone (PersonalCalls): the code says enough.
    public string? Error { get; init; }

    // A failure's code (ToolError.Codes), and whether it came with a hint: that there was one, never what it said.
    public string? ErrorCode { get; init; }
    public bool Hinted { get; init; }

    // The failure of the same tool this call follows, shortly after and in the same turn: with Success, what came
    // of it. None where nothing had failed.
    public FailedToolCall? RetryOf { get; init; }
}

public sealed record FailedToolCall(string? ErrorCode, bool Hinted);