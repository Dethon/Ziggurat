using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Filing;

// How a folder comes to another place or another name. No two of one name are ever side by side, whatever their case, so
// it is renamed and moved in the order in which nothing clashes on the way.
public static class MailFolderSteps
{
    // The longest name Outlook takes.
    public const int MostName = 255;

    public static int NumberOf(MailPlace? parent) => parent?.Folder.Id ?? MailStep.AtTheTop;

    // Null `parent` is the top.
    public static IReadOnlyList<MailStep> Place(MailTree tree, MailPlace folder, MailPlace? parent, string name)
    {
        var (id, was) = (folder.Folder.Id, folder.Folder.Name);
        var move = new MailStep(id, MailAspect.Parent, NumberOf(folder.Parent), NumberOf(parent));
        var rename = MailStep.Rename(id, was, name);
        if (move.Was == move.Becomes || name == was)
        {
            return [.. new[] { move, rename }.Where(step => step.Was != step.Becomes || step.Names is { } names && names.Was != names.Becomes)];
        }

        if (!IsTaken(tree, folder.Parent, name, folder))
        {
            return [rename, move];
        }

        if (!IsTaken(tree, parent, was, folder))
        {
            return [move, rename];
        }

        var between = FreeName(name, [.. NamesIn(tree, folder.Parent), .. NamesIn(tree, parent)]);
        return [MailStep.Rename(id, was, between), move, MailStep.Rename(id, between, name)];
    }

    // Into the deleted ones with all it holds, by a name of its own there where another has its own already.
    public static IReadOnlyList<MailStep> ThrowAway(MailTree tree, MailPlace folder, MailPlace deleted) =>
        Place(tree, folder, deleted, FreeName(folder.Folder.Name, NamesIn(tree, deleted)));

    public static bool IsTaken(MailTree tree, MailPlace? parent, string name, MailPlace? but = null) =>
        tree.In(parent).Any(place => place != but && place.Folder.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static string FreeName(string name, IReadOnlyCollection<string> taken) =>
        Enumerable.Range(1, taken.Count + 1)
            .Select(n => n == 1 ? name : $"{name[..Math.Min(name.Length, MostName - 6)]} ({n})")
            .First(one => !taken.Contains(one, StringComparer.OrdinalIgnoreCase));

    public static IReadOnlyList<string> NamesIn(MailTree tree, MailPlace? parent) => [.. tree.In(parent).Select(place => place.Folder.Name)];
}