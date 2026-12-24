using System.Text.Json.Serialization;
using Domain.DTOs.Channel;

namespace Domain.DTOs.WebChat;

// How a tool call answered: ran, ran and failed (a thrown call or an `ok:false` envelope), or never ran
// because nobody let it (a person turned it down, or an app's ask could ask nobody).
public enum ToolCallOutcome
{
    Done,
    Failed,
    Declined
}

// One tool call as a page draws it: what was called, with what, and what came back. The call and its
// answer travel apart (the call as the model writes it, the answer once it ran), so each is a step of
// its own under the same CallId, and a page folds them together (Merge, Upsert). Arguments and Result
// are already shaped for reading (ToolSteps): a long value is cut where it stands, saying how much was
// left out, so neither a file write's content nor a web page's text travels whole. A field that says nothing
// is not written, nor is one read off the others: a long conversation is read with thousands of these.
public sealed record ToolCallStep
{
    public required string CallId { get; init; }

    // As the model called it, server-qualified (mcp__timers__timer_set); none on an answer alone.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    // A JSON object; none on an answer alone.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Arguments { get; init; }

    // JSON when the tool answered JSON, else its text; none until it answered.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Result { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolCallOutcome? Outcome { get; init; }

    // The pictures its answer showed the model, as the chat keeps copies of them (ToolImages); none on a
    // call, nor on an answer that showed none.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AttachmentReference>? Images { get; init; }

    // The files its answer put in front of the person (file_show), as the chat keeps copies of them: drawn
    // in the reply itself, where the pictures above are only what the model looked at. None on a call,
    // nor on an answer that showed the person nothing; a page from before reads none and draws the call alone.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AttachmentReference>? Shown { get; init; }

    // What the worker a run_subagent call ran did on its way to its answer, in the order it did it; none
    // on any other call. Each arrives as it happens under the call's id and is folded in by its place
    // (WorkerStep.Upsert), so a page from before, which reads none, draws the call as it always did.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<WorkerStep>? Steps { get; init; }

    // The conversation was summarised once the round this call was the last of had answered, and the
    // turn carried on from the summary; none on any other call. It arrives under the call's id as the
    // summary is begun and again as it is written, so a page from before, which reads none, draws the
    // call as it always did. On a call a worker made (Steps), it is the worker's run that was.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactionMark? Compacted { get; init; }

    // What went wrong with the model's answers after this call that did not end the turn (TemporaryError):
    // each was asked for again, or the call run all the same. It arrives under the call's id, so a page from
    // before, which reads none, draws the call as it always did. On a call a worker made (Steps), it is the
    // worker's run that went on.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ErrorsAfter { get; init; }

    [JsonIgnore]
    public bool HasAnswered => Outcome is not null;

    // Only what came after a call, said under its id: nothing to draw where the call itself is not.
    [JsonIgnore]
    public bool IsAMarkAlone => Name is null && !HasAnswered && (Compacted is not null || ErrorsAfter is not null);

    // How far the call had got: one for the call, one more once it answered, what its worker did, how
    // far a summary written after it had, and the errors after it.
    [JsonIgnore]
    public int Progress =>
        (HasAnswered ? 2 : 1) + (Steps?.Sum(s => s.Tool?.Progress ?? 1) ?? 0) + (Compacted?.Progress ?? 0)
        + (ErrorsAfter?.Count ?? 0);

    // The later step's fields over this one's: an answer keeps its call's name and arguments. A mark is
    // never taken back to an earlier state: a page handed "begun" again (a resume) after "written" keeps
    // what it drew. Nor is an error said twice: a page may be handed one again, and the same words twice over
    // say no more.
    public ToolCallStep Merge(ToolCallStep later) => this with
    {
        Name = later.Name ?? Name,
        Arguments = later.Arguments ?? Arguments,
        Result = later.Result ?? Result,
        Outcome = later.Outcome ?? Outcome,
        Images = later.Images ?? Images,
        Shown = later.Shown ?? Shown,
        Steps = later.Steps is null ? Steps : WorkerStep.Upsert(Steps, later.Steps),
        Compacted = later.Compacted is { } mark && mark.Progress >= (Compacted?.Progress ?? 0) ? mark : Compacted,
        ErrorsAfter = later.ErrorsAfter is null ? ErrorsAfter : [.. (ErrorsAfter ?? []).Union(later.ErrorsAfter)]
    };

    // A step folded into a list by its call: the call it answers updated in place, or appended. Doing it
    // twice changes nothing, so a page handed a step again (a resume) draws it once.
    public static IReadOnlyList<ToolCallStep> Upsert(IReadOnlyList<ToolCallStep>? steps, ToolCallStep step)
    {
        var list = steps ?? [];
        var at = list.Select((s, i) => (s, i)).FirstOrDefault(x => x.s.CallId == step.CallId, (null!, -1)).Item2;
        return at < 0 ? [.. list, step] : [.. list.Take(at), list[at].Merge(step), .. list.Skip(at + 1)];
    }

    public static IReadOnlyList<ToolCallStep> Upsert(IReadOnlyList<ToolCallStep>? steps, IEnumerable<ToolCallStep> more) =>
        more.Aggregate(steps ?? [], Upsert);
}

// A conversation summarised while a turn was at work (ConversationCompaction.AfterCallId), as a reader is
// told of it: about how many tokens it read as before, and after once the summary is written. Said
// three times at most, each state the whole of what is known: begun (no TokensAfter), written, or
// withdrawn where the summary did not come and the conversation goes on whole.
public sealed record CompactionMark(int TokensBefore, int? TokensAfter = null, bool Withdrawn = false)
{
    public bool IsWritten => TokensAfter is not null && !Withdrawn;

    public bool InProgress => TokensAfter is null && !Withdrawn;

    // One once begun, one more once it is settled either way.
    public int Progress => InProgress ? 1 : 2;
}

// One thing a worker did inside the call that ran it: some reasoning, or a tool call with its answer.
// Exactly one of the two is set. At is its place among the worker's steps, which is what a page folds it
// in by: a call and its answer share a place, and a step handed again (a resume) lands on itself.
public sealed record WorkerStep(
    int At,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reasoning = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ToolCallStep? Tool = null)
{
    public static IReadOnlyList<WorkerStep> Upsert(IReadOnlyList<WorkerStep>? steps, IEnumerable<WorkerStep> more) =>
    [
        .. (steps ?? []).Concat(more)
            .GroupBy(s => s.At)
            .OrderBy(g => g.Key)
            .Select(g => g.Aggregate((had, later) => had with
            {
                Reasoning = later.Reasoning ?? had.Reasoning,
                Tool = had.Tool is { } tool && later.Tool is { } answer ? tool.Merge(answer) : later.Tool ?? had.Tool
            }))
    ];
}

// One thing a turn did on its way to its words, as the history keeps it: some reasoning, or a tool call
// with its answer. Exactly one of the two is set.
public sealed record TurnStep(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reasoning = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ToolCallStep? Tool = null);

// The steps of one message of a history read outlined (ChatHistoryMessage.StepsOutlined), in full: asked for
// by its entry id as its group is opened.
public sealed record EntrySteps(string EntryId, IReadOnlyList<TurnStep>? Steps, IReadOnlyList<TurnStep>? StepsAfter);