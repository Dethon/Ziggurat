using System.Globalization;
using Domain.DTOs.Sugary;
using Domain.Tools.Sugary;
using McpServerSugary.Refusals;

namespace McpServerSugary.Store;

// What makes a session of exercise one the log keeps, however it arrives: started with a tap,
// stopped with another, or added afterwards. Each answer is the refusal, or null.
// The rules refuse and never move a time she gave: the times kept are always the ones she chose.
public static class ExerciseRules
{
    // Long enough for a hike, short enough to catch a session she forgot to stop.
    public static readonly TimeSpan MaxLength = TimeSpan.FromHours(12);

    // Her phone's clock can be a little ahead of the server's.
    public static readonly TimeSpan FutureSlack = TimeSpan.FromMinutes(5);

    private const int MaxNameLength = 40;
    private const int MaxNoteLength = 200;

    public static Refusal? Problem(
        ExerciseKind? kind, string? name, DateTimeOffset? start, DateTimeOffset? end, string? note, DateTimeOffset now)
    {
        if (start is not { } first)
        {
            return new Refusal(RefusalCode.NoTime, "A session needs the time it started.");
        }

        var latest = now + FutureSlack;
        return kind switch
        {
            null => new Refusal(
                RefusalCode.UnknownWord, "A session is a walk, the gym or another kind.", ("field", "kind")),
            ExerciseKind.Other when Name(kind, name) is null => new Refusal(
                RefusalCode.BadName, "Another kind of exercise needs a name.", ("max", MaxNameLength)),
            _ when Name(kind, name)?.Length > MaxNameLength => new Refusal(
                RefusalCode.BadName, $"A name can be at most {MaxNameLength} characters.", ("max", MaxNameLength)),
            _ when Note(note)?.Length > MaxNoteLength => new Refusal(
                RefusalCode.NoteTooLong, $"A note can be at most {MaxNoteLength} characters.", ("max", MaxNoteLength)),
            _ when end <= first => new Refusal(RefusalCode.EndsBeforeStart, "A session has to end after it starts."),
            _ when first > latest || end > latest => new Refusal(
                RefusalCode.InFuture, "A session can't start or end in the future."),
            _ when end - first > MaxLength => new Refusal(
                RefusalCode.SessionTooLong, $"A session can be at most {MaxLength.TotalHours:0} hours.",
                ("max", (int)MaxLength.TotalMinutes)),
            _ => null
        };
    }

    // One session runs at a time: a second one running is a forgotten stop or a second phone, and
    // stopping the first for her would save an end she never chose.
    public static Refusal Running(DateTimeOffset startedAtHome) => new(
        RefusalCode.SessionRunning,
        $"Another session has been running since {startedAtHome.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}. Stop it first.",
        ("since", startedAtHome));

    // The kind as the API spells it ("walk", "gym", "other"); anything else is no kind at all, so a
    // typo is refused by a rule rather than failing to bind.
    public static ExerciseKind? Kind(string? word) =>
        Enum.GetValues<ExerciseKind>().Cast<ExerciseKind?>()
            .FirstOrDefault(kind => SugaryTables.Word(kind!.Value) == word);

    // Only another kind carries a name: a walk is a walk.
    public static string? Name(ExerciseKind? kind, string? name) =>
        kind is ExerciseKind.Other && !string.IsNullOrWhiteSpace(name) ? name.Trim() : null;

    public static string? Note(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();
}