using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Filing;

public static class MailUndo
{
    // What puts back everything these operations did, the newest first. Each message goes back by one step, from where the
    // last of them left it to where it was before the first; then each folder, by every step it took and in turn, since one
    // may stand on another. The messages first: a folder made only goes once it is empty. Each contact goes back by one step
    // too.
    public static IReadOnlyList<MailStep> Of(IEnumerable<IReadOnlyList<MailStep>> operations, MailTree tree)
    {
        var done = operations.Select(steps => steps.Where(step => step.State == MailStepState.Done).ToList()).ToList();
        return
        [
            .. done
                .SelectMany(steps => steps.Where(step => step is { IsOfAFolder: false, Contact: null }))
                .GroupBy(step => (step.Number, step.Of))
                .Select(steps => steps.Skip(1).Aggregate(
                    steps.First().Undoing,
                    // One that somebody changed between two of them goes back no further than that.
                    (back, step) => step.Becomes == back.Becomes ? back with { Becomes = step.Was } : back))
                .Where(step => step.Was != step.Becomes),
            .. done
                .SelectMany(steps => steps.Where(step => step.Contact is not null))
                .GroupBy(step => step.Number)
                .Select(steps => steps.Skip(1).Aggregate(
                    steps.First().Undoing,
                    (back, step) => step.Contact!.Becomes == back.Contact!.Becomes
                        ? back with { Contact = back.Contact with { Becomes = step.Contact.Was } }
                        : back))
                .Where(step => step.Contact!.Was != step.Contact.Becomes),
            .. Folders(done.SelectMany(steps => steps.Where(step => step.IsOfAFolder).Reverse()).Select(step => step.Undoing), tree)
        ];
    }

    // A folder that was made goes to the deleted ones, by another name where its own is taken there.
    private static IEnumerable<MailStep> Folders(IEnumerable<MailStep> steps, MailTree tree)
    {
        var names = tree.Folders.ToDictionary(place => place.Folder.Id, place => place.Folder.Name);
        var thrownAway = tree.Deleted is { } deleted ? MailFolderSteps.NamesIn(tree, deleted).ToList() : [];
        foreach (var step in steps)
        {
            if (step.Names is { } renamed)
            {
                names[step.Number] = renamed.Becomes;
            }
            else if (step.Becomes == MailStep.NotMade && names.TryGetValue(step.Number, out var name))
            {
                var free = MailFolderSteps.FreeName(
                    name, [.. thrownAway, .. MailFolderSteps.NamesIn(tree, tree.At(step.Number)?.Parent).Where(taken => taken != name)]);
                thrownAway.Add(free);
                if (free != name)
                {
                    yield return MailStep.Rename(step.Number, name, free);
                }
            }

            yield return step;
        }
    }
}