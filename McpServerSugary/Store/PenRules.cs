using McpServerSugary.Refusals;

namespace McpServerSugary.Store;

// What makes a pen one the app keeps, and which reminder an open pen is owed today. Each problem is
// the refusal, or null.
public static class PenRules
{
    // Rapid pens last about four weeks open and the longest-lasting basal ones eight; this catches a
    // slipped digit, not a clinical limit.
    public const int MaxDays = 120;

    public const int MaxInsulin = 40;

    // Her phone can be a day ahead of the home's calendar, travelling east.
    public const int FutureSlackDays = 1;

    public static readonly Refusal UnknownKind = new(
        RefusalCode.UnknownWord, "A pen is rapid or basal.", ("field", "kind"));

    public static Refusal? Problem(string? insulin, DateOnly? openedOn, int? days, DateOnly today) =>
        (insulin?.Trim(), openedOn, days) switch
        {
            (null or "", _, _) => new Refusal(
                RefusalCode.BadName, "A pen needs the insulin's name.", ("max", MaxInsulin)),
            ({ Length: > MaxInsulin }, _, _) => new Refusal(
                RefusalCode.BadName, $"The insulin's name can be at most {MaxInsulin} characters.", ("max", MaxInsulin)),
            (_, null, _) => new Refusal(RefusalCode.NoDay, "A pen needs the day it was first used."),
            (_, { } opened, _) when opened > today.AddDays(FutureSlackDays) => new Refusal(
                RefusalCode.InFuture, "A pen can't be first used after today."),
            (_, _, null or < 1 or > MaxDays) => new Refusal(
                RefusalCode.PenDaysOutOfRange, $"A pen lasts between 1 and {MaxDays} days.", ("max", MaxDays)),
            _ => null
        };

    // A new pen replaces the open one of its kind, which was in use for a day at least.
    public static Refusal NotNewer(DateOnly openedOn) => new(
        RefusalCode.PenNotNewer, "A new pen is first used after the day the one it replaces was.", ("openedOn", openedOn));

    // A replaced pen was in use from the day it was opened to the day it was replaced.
    public static Refusal? AfterReplacement(DateOnly? openedOn, DateOnly? replacedOn) => openedOn > replacedOn
        ? new Refusal(RefusalCode.PenAfterReplacement, "A pen can't be first used after the day it was replaced.",
            ("replacedOn", replacedOn))
        : null;

    // The day before she is told it is tomorrow; from the day on, that it is today, so a server that
    // was down on the day still tells her once it is back. A missed day-before is not sent late.
    public static PenReminder? Due(Pen pen, DateOnly today) => pen switch
    {
        { ReplacedOn: not null } => null,
        _ when today >= pen.ReplaceOn => pen.TodaySentFor == pen.ReplaceOn ? null : PenReminder.Today,
        _ when today == pen.ReplaceOn.AddDays(-1) => pen.TomorrowSentFor == pen.ReplaceOn ? null : PenReminder.Tomorrow,
        _ => null
    };
}