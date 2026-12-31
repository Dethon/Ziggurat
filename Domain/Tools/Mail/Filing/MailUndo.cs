using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Filing;

public static class MailUndo
{
    // What puts back everything these operations did, the newest first: each message by one step, from where the last of them
    // left it to where it was before the first.
    public static IReadOnlyList<MailStep> Of(IEnumerable<IReadOnlyList<MailStep>> operations) =>
    [
        .. operations
            .SelectMany(steps => steps.Where(step => step.State == MailStepState.Done))
            .GroupBy(step => (step.Number, step.Of))
            .Select(steps => steps.Skip(1).Aggregate(
                new MailStep(steps.Key.Number, steps.Key.Of, Was: steps.First().Becomes, Becomes: steps.First().Was),
                // One that somebody changed between two of them goes back no further than that.
                (back, step) => step.Becomes == back.Becomes ? back with { Becomes = step.Was } : back))
            .Where(step => step.Was != step.Becomes)
    ];
}