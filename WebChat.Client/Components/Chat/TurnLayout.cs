using Domain.DTOs.WebChat;
using Domain.Tools.Ask;
using WebChat.Client.Models;

namespace WebChat.Client.Components.Chat;

public enum ActivityKind
{
    Reasoning,
    Words,
    Tool,

    // What went wrong with an answer of the model's that the reply went on past (ToolCallStep.ErrorsAfter).
    Error,

    // A worker's run summarised while it was at work (ToolDisplay.WorkerSteps). Never a reply's own
    // step: its summary is a line between its groups (TurnLayout.Segments).
    Summary
}

// One thing a reply did on its way to its answer, as the page draws it: reasoning, words it said before
// carrying on (interim words), or a tool call with its answer. Of a worker's, also where its run was
// summarised (Summarised, the mark of an ActivityKind.Summary step).
public sealed record ActivityStep(
    ActivityKind Kind, string? Text = null, ToolCallStep? Tool = null, CompactionMark? Summarised = null)
{
    // The message (by entry id) whose steps the page holds the outline of alone, this one among them; none on
    // a step drawn whole. Unread: the rest of them could not be read.
    public string? OutlineOf { get; init; }
    public bool Unread { get; init; }

    // The errors after a call, each a step of its own under it.
    public static IEnumerable<ActivityStep> ErrorsAfter(ToolCallStep? call) =>
        (call?.ErrorsAfter ?? []).Select(error => new ActivityStep(ActivityKind.Error, error));
}

// A stretch of what a reply did, drawn as a group of its own: the whole of it, or one side of a place
// its conversation was summarised while it was at work (EndedBy, the mark its last call carries, drawn
// as a line under the group; none on the last stretch, which the reply's answer follows). Key is what
// the group is remembered open by; Live and Answered are the group's own (TurnActivity).
public sealed record ActivitySegment(
    IReadOnlyList<ActivityStep> Steps, CompactionMark? EndedBy, string Key, bool Live, bool Answered)
{
    // The calls the whole reply's to-do list is read off (TodoDisplay), on its last stretch alone.
    public IReadOnlyList<ToolCallStep> Todos { get; init; } = [];
}

// How the page draws a conversation's replies: everything a reply did between the person's message and
// its answer — reasoning, interim words, every tool call — is one group of activity, and the answer is
// its own bubble. A render-only projection of the stored messages, which stay one per provider message
// (what streams, what entry ids name, what rewrites read), so every index the page's actions take is an
// index into these rows, one per bubble as before.
//
// A run of assistant messages is one reply. Its answer is words nothing followed: words a call came
// after are interim, and a reply cut before it spoke again (a steer, a stop) is a group with no answer.
// A person's message ends a run, which is how a steer splits one reply's activity in two. The error a turn
// ended on is a row of its own; one it went on past is a step of the group. Words right after words with
// no tool call between them are two replies (a fire answered beside the person's turn), unless the second
// carries the first on (a Continue), when they are one answer, named as the reply it continues.
//
// A reply still being written has no answer yet: nothing says its latest words are the last of it until
// it ends, and a call may still follow them. They are activity until then (drawn whole while they are
// written and kept under the group's line once a call follows them, TurnActivity), so words never show as an answer and then go into the group. Words of a stored
// message (one with an entry id) were an answer already and stay one: the stream is under way before its
// first message is drawn, and a Continue adds to the answer it continues.
public static class TurnLayout
{
    // replyInProgress: the last reply is still being written.
    public static IReadOnlyList<ChatMessageModel> Rows(IReadOnlyList<ChatMessageModel> messages, bool replyInProgress = false)
    {
        var rows = new List<ChatMessageModel>(messages.Count);
        var run = new Run();
        foreach (var message in messages)
        {
            if (message is not { Role: "assistant", NoReply: false, IsError: false })
            {
                run.FlushInto(rows);
                rows.Add(message);
                continue;
            }

            if (run.StartsAnotherReply(message))
            {
                run.FlushInto(rows);
            }

            run.Add(message);
        }

        run.FlushInto(rows, inProgress: replyInProgress);
        return rows;
    }

    // A reply's activity as the groups it is drawn as: split after each call the conversation was
    // summarised after (ToolCallStep.Compacted), so the summary is a line between what was done before
    // it and what has been done since, and never something to find inside a folded group. A summary
    // still being written splits a reply that is still at work, and nothing once the reply is over (a
    // stop cut it off); one taken back splits nothing. The first group keeps the reply's own key, so one
    // left open stays open when a summary is begun under it.
    //
    // What was done before a summary is over, and was cut short by nothing: only the last group is the
    // reply's to be live in or cut off in. A reply at work past a written summary has that group before
    // it has done anything in it, as a reply has one before its first word; one still waiting on the
    // summary has the line alone, which is its sign of progress. A reply that ended with nothing done
    // since its summary was cut off in the group before it, which says so.
    public static IReadOnlyList<ActivitySegment> Segments(
        IReadOnlyList<ActivityStep> activity, string key, bool live, bool answered = false)
    {
        var segments = Split(activity, key, live, answered);
        return TodoDisplay.Standing(activity, live) is { Count: > 0 } todos
            ? [.. segments.Select((segment, at) => at == segments.Count - 1 ? segment with { Todos = todos } : segment)]
            : segments;
    }

    private static IReadOnlyList<ActivitySegment> Split(
        IReadOnlyList<ActivityStep> activity, string key, bool live, bool answered)
    {
        List<ActivitySegment> before = [];
        List<ActivityStep> steps = [];
        var segmentKey = key;
        foreach (var step in activity)
        {
            steps.Add(step);
            if (step.Tool is { Compacted: { Withdrawn: false } mark } call && (mark.IsWritten || live))
            {
                before.Add(new ActivitySegment([.. steps], mark, segmentKey, Live: false, Answered: true));
                steps = [];
                segmentKey = $"{key}/after/{call.CallId}";
            }
        }

        if (steps.Count > 0 || before is [.., { EndedBy.IsWritten: true }] && live)
        {
            return [.. before, new ActivitySegment(steps, null, segmentKey, live, answered)];
        }

        return before is [.. var earlier, var last] && !live
            ? [.. earlier, last with { Answered = answered }]
            : before;
    }

    // The key a reply's group is remembered by while it streams and once it is kept: its first message's
    // provider id, which the stream and the kept bubble share.
    public static string KeyOf(ChatMessageModel row, int index) =>
        row.Activity is { Count: > 0 } && row.RunKey is { } key ? key : $"row:{index}";

    private sealed class Run
    {
        private readonly List<ChatMessageModel> _messages = [];
        private readonly List<Step> _steps = [];

        // Answers whose calls are not drawn yet: a turn's answers all come under one id, kept where the
        // first of them was drawn, ahead of the later calls they answer.
        private readonly Dictionary<string, ToolCallStep> _early = [];

        private sealed record Step(ActivityStep Activity, ChatMessageModel? Source, bool Interrupted);

        public bool StartsAnotherReply(ChatMessageModel message) =>
            !string.IsNullOrWhiteSpace(message.Content)
            && !message.ContinuesPrevious
            && message.Steps?.Any(s => s.Tool is not null) != true
            && _steps.FindLastIndex(s => s.Activity.Kind == ActivityKind.Words) is var words and >= 0
            && !_steps.Skip(words + 1).Any(s => s.Activity.Kind == ActivityKind.Tool);

        public void Add(ChatMessageModel message)
        {
            _messages.Add(message);
            AddSteps(message.Steps, message);
            if (!string.IsNullOrWhiteSpace(message.Reasoning))
            {
                _steps.Add(new Step(new ActivityStep(ActivityKind.Reasoning, message.Reasoning), null, false));
            }

            // Blank lines a model wrote before a call are not words: the history keeps none of them, and
            // drawn as words they would end the reply before them as its answer.
            if (!string.IsNullOrWhiteSpace(message.Content))
            {
                AddWords(message);
            }

            foreach (var tool in message.Tools ?? [])
            {
                AddTool(tool);
            }

            AddSteps(message.StepsAfter, message);
        }

        // What followed a Continue is the rest of the words it continues: joined to them, moved to where
        // the rest was said, and named as the reply it continues.
        private void AddWords(ChatMessageModel message)
        {
            var previous = _steps.FindLastIndex(s => s.Activity.Kind == ActivityKind.Words);
            if (message.ContinuesPrevious && previous >= 0)
            {
                var continued = _steps[previous];
                _steps.RemoveAt(previous);
                _steps.Add(continued with
                {
                    Activity = continued.Activity with { Text = continued.Activity.Text + message.Content },
                    Interrupted = message.IsInterrupted
                });
                return;
            }

            _steps.Add(new Step(new ActivityStep(ActivityKind.Words, message.Content), message, message.IsInterrupted));
        }

        // An outlined thought is a blank, and still a step.
        private void AddSteps(IReadOnlyList<TurnStep>? steps, ChatMessageModel of)
        {
            var outlineOf = of.StepsOutlined ? of.EntryId : null;
            foreach (var step in steps ?? [])
            {
                if (step.Tool is { } tool)
                {
                    AddTool(tool, outlineOf, of.StepsUnread);
                }
                else if (outlineOf is not null || !string.IsNullOrWhiteSpace(step.Reasoning))
                {
                    _steps.Add(new Step(
                        new ActivityStep(ActivityKind.Reasoning, step.Reasoning) { OutlineOf = outlineOf, Unread = of.StepsUnread },
                        null, false));
                }
            }
        }

        // A call's answer folds into the call wherever it was drawn. An answer met before its call waits for
        // it, so each call is drawn where it was made; one whose call never comes is a step of its own at the
        // end (FlushInto).
        private void AddTool(ToolCallStep tool, string? outlineOf = null, bool unread = false)
        {
            var at = _steps.FindIndex(s => s.Activity.Tool?.CallId == tool.CallId);
            if (at < 0 && tool.Name is null)
            {
                _early[tool.CallId] = _early.TryGetValue(tool.CallId, out var held) ? held.Merge(tool) : tool;
                return;
            }

            if (at < 0)
            {
                // Words that only repeat the question this call asks are not drawn: the call and its card
                // say it (AskedQuestion).
                if (_steps is [.., { Activity: { Kind: ActivityKind.Words, Text: var said } }]
                    && AskedQuestion.Of(tool) is { } question && AskedQuestion.IsOnlyRepeatedBy(question, said))
                {
                    _steps.RemoveAt(_steps.Count - 1);
                }

                var call = _early.Remove(tool.CallId, out var answer) ? tool.Merge(answer) : tool;
                _steps.Add(new Step(
                    new ActivityStep(ActivityKind.Tool, Tool: call) { OutlineOf = outlineOf, Unread = unread }, null, false));
                return;
            }

            var existing = _steps[at];
            _steps[at] = existing with { Activity = existing.Activity with { Tool = existing.Activity.Tool!.Merge(tool) } };
        }

        public void FlushInto(List<ChatMessageModel> rows, bool inProgress = false)
        {
            if (_messages.Count == 0)
            {
                return;
            }

            // Answers whose calls never came go before the reply's closing words, never after them.
            var closing = _steps is [.., { Activity.Kind: ActivityKind.Words }] ? 1 : 0;
            // A mark alone is no answer: its call is another reply's (a turn carried on from that round).
            _steps.InsertRange(_steps.Count - closing,
                _early.Values.Where(answer => !answer.IsAMarkAlone)
                    .Select(answer => new Step(new ActivityStep(ActivityKind.Tool, Tool: answer), null, false)));
            _early.Clear();

            var answer = _steps is [.., { Activity.Kind: ActivityKind.Words } last]
                         && !(inProgress && last.Source?.EntryId is null)
                ? last
                : null;
            var activity = (answer is null ? _steps : _steps.Take(_steps.Count - 1))
                .SelectMany(s => ActivityStep.ErrorsAfter(s.Activity.Tool).Prepend(s.Activity))
                .ToList();
            var anchor = answer?.Source
                         ?? _messages.LastOrDefault(m => m.EntryId is not null)
                         ?? _messages[^1];

            rows.Add(anchor with
            {
                Content = answer?.Activity.Text ?? "",
                // With no answer the mark is wherever the reply was cut: on words a call followed, or on
                // the last result it got, neither of which need be the message the row is named by.
                IsInterrupted = answer?.Interrupted ?? _messages.Any(m => m.IsInterrupted),
                Reasoning = null,
                Tools = null,
                Steps = null,
                StepsAfter = null,
                Activity = activity,
                RunKey = _messages[0].MessageId ?? _messages[0].EntryId,
                Versions = _messages.Select(m => m.Versions).FirstOrDefault(v => v is not null),
                VersionsWithin = _messages.SelectMany(m => m.VersionsWithin ?? []).ToList() is { Count: > 0 } within ? within : null,
                ToolsCalled = anchor.ToolsCalled ?? _messages.Select(m => m.ToolsCalled).LastOrDefault(t => t is not null),
                Attachments = _messages.SelectMany(m => m.Attachments ?? []).ToList() is { Count: > 0 } files ? files : null
            });

            _messages.Clear();
            _steps.Clear();
        }
    }
}