using System.Collections.Concurrent;
using Domain.Tools;

namespace McpServerApps.Background;

// What a run said and was refused, as it happened, so a run that is cut short has what came before. Kept
// for a check alone, whose author it is: a real run's console is kept of nobody's.
public sealed class ScriptRecord
{
    private const int MaxEntries = 200;
    private const int MaxText = 2000;

    private readonly ConcurrentQueue<ScriptLog> _console = new();
    private readonly ConcurrentQueue<RefusedCall> _refused = new();

    public IReadOnlyList<ScriptLog> Console => [.. _console];

    public IReadOnlyList<RefusedCall> Refused => [.. _refused];

    internal void Said(ScriptLog line) => Add(_console, line with { Text = Clip(line.Text) });

    internal void Answered(string call, ScriptAnswer answer)
    {
        if (answer is ScriptAnswer.Refused { Envelope: var envelope } && ToolErrorResult.FromEnvelope(envelope) is { } refused)
        {
            Add(_refused, new RefusedCall(call, refused.ErrorCode, Clip(refused.Message)));
        }
    }

    private static void Add<T>(ConcurrentQueue<T> kept, T entry)
    {
        if (kept.Count < MaxEntries)
        {
            kept.Enqueue(entry);
        }
    }

    private static string Clip(string text) => text.Length > MaxText ? $"{text[..MaxText]}…" : text;
}

public sealed record RefusedCall(string Call, string ErrorCode, string Message);