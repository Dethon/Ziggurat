namespace Domain.Agents;

// Where one run of a worker is kept: under the conversation of the agent that ran it, by the id the
// run's answer names, so that agent can hand the same worker more to do with what it did still in view.
// A history key like its parent's (IThreadStateStore), and never one that reads as a chat conversation's.
public readonly record struct WorkerRunKey(AgentKey Parent, string RunId)
{
    private const string Prefix = "agent-run:";
    private const int IdLength = 8;

    public override string ToString() => $"{Prefix}{RunId}:{Parent}";

    public static string NewRunId() => Guid.NewGuid().ToString("N")[..IdLength];

    // An id is the model's word by the time it comes back, and goes into a key: only what NewRunId writes.
    public static bool IsRunId(string? runId) =>
        runId is { Length: IdLength } && runId.All(char.IsAsciiHexDigitLower);

    // The history key of the conversation a rendered run is kept under; none for a key that is no run's.
    public static string? ParentOf(string rendered) =>
        rendered.StartsWith(Prefix, StringComparison.Ordinal)
        && rendered.IndexOf(':', Prefix.Length) is > 0 and var at
            ? rendered[(at + 1)..]
            : null;
}