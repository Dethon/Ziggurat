using System.Collections.Concurrent;
using Domain.Tools;
using McpServerApps.Checks;

namespace McpServerApps.Background;

// What a run said and was refused, as it happened, so a run that is cut short has what came before. Kept
// for a check alone, whose author it is: a real run's console is kept of nobody's.
public sealed class ScriptRecord
{
    public const int MaxEntries = 200;
    private const int MaxText = 2000;

    private readonly ConcurrentQueue<ScriptLog> _console = new();
    private readonly ConcurrentQueue<RefusedCall> _refused = new();
    private int _errors;
    private int _chatter;

    // As many of its errors as of all else it said, since a script that logs on every row is heard out long before
    // the error that breaks it: whoever writes a report cuts the two together (ConsoleEntry.Kept).
    public IReadOnlyList<ScriptLog> Console => [.. _console];

    public IReadOnlyList<RefusedCall> Refused => [.. _refused];

    internal void Said(ScriptLog line)
    {
        if ((line.Level == ConsoleEntry.Error ? ++_errors : ++_chatter) <= MaxEntries)
        {
            _console.Enqueue(line with { Text = Clip(line.Text) });
        }
    }

    internal void Answered(string call, ScriptAnswer answer)
    {
        if (_refused.Count < MaxEntries && answer is ScriptAnswer.Refused { Envelope: var envelope } && ToolErrorResult.FromEnvelope(envelope) is { } refused)
        {
            _refused.Enqueue(new RefusedCall(call, refused.ErrorCode, Clip(refused.Message)));
        }
    }

    private static string Clip(string text) => text.Length > MaxText ? $"{text[..MaxText]}…" : text;
}

public sealed record RefusedCall(string Call, string ErrorCode, string Message);