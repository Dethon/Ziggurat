using System.Globalization;
using McpServerSugary.Refusals;

namespace McpServerSugary.Store;

// What makes a period one the log keeps. Each answer is the refusal, or null. The
// rules refuse and never move a day she gave: the days kept are always the ones she chose.
public static class PeriodRules
{
    // Long enough for any period, short enough to catch an end a month out by a slip.
    public const int MaxDays = 31;

    // Her phone can be a day ahead of the home's calendar, travelling east.
    public const int FutureSlackDays = 1;

    public static Refusal? Problem(DateOnly? start, DateOnly? end, DateOnly today, IEnumerable<Period> others)
    {
        if (start is not { } first)
        {
            return new Refusal(RefusalCode.NoDay, "A period needs the day it started.");
        }

        var latest = today.AddDays(FutureSlackDays);
        return end switch
        {
            { } last when last < first => new Refusal(
                RefusalCode.EndsBeforeStart, "A period can't end before it starts."),
            _ when first > latest || end > latest => new Refusal(
                RefusalCode.InFuture, "A period can't start or end after today."),
            { } last when last.DayNumber - first.DayNumber + 1 > MaxDays => new Refusal(
                RefusalCode.PeriodTooLong, $"A period can be at most {MaxDays} days.", ("max", MaxDays)),
            _ => Overlap(first, end, others)
        };
    }

    // No day is in two periods. An ongoing period reaches every day after its start, so the one
    // before a new period is named as still going rather than as overlapping it.
    private static Refusal? Overlap(DateOnly start, DateOnly? end, IEnumerable<Period> others) =>
        others
            .Where(other => other.Start <= (end ?? DateOnly.MaxValue) && start <= (other.End ?? DateOnly.MaxValue))
            .OrderBy(other => other.Start)
            .Select(other => other.End is null && other.Start < start
                ? new Refusal(RefusalCode.PeriodStillOpen,
                    $"The period that started on {Day(other.Start)} hasn't ended. End it first.", ("start", other.Start))
                : new Refusal(RefusalCode.PeriodOverlaps,
                    $"It overlaps the period that started on {Day(other.Start)}.", ("start", other.Start)))
            .FirstOrDefault();

    public static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}