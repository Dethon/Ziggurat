using Domain.DTOs.Mail;
using Domain.Tools.Mail;
using Domain.Tools.Mail.Filing;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail;

// Any folder put anywhere by any name: it gets there, and nothing on the way is refused for a name beside it.
public class MailFolderStepsTests
{
    private const int Trash = 1;

    private static MailTree Tree(IEnumerable<(int Id, int Parent, string Name)> folders) => new(
        [
            .. folders.Select(folder => new IndexedFolder(folder.Id, $"f-{folder.Id}", folder.Parent == MailStep.AtTheTop ? null : $"f-{folder.Parent}",
                folder.Name, folder.Id == Trash ? MailFolderRole.Deleted : null, IsCopied: true, null))
        ]);

    [Theory]
    [InlineData("A", "", "A2", "A>A2")]
    [InlineData("A", "", "a", "A>a")]
    [InlineData("A", "B", "A", "B")]
    [InlineData("A", "B", "C", "A>C B")]
    // Its new name is taken where it is, so it moves first.
    [InlineData("A", "B", "B", "B A>B")]
    // And its old one is taken where it goes.
    [InlineData("A", "D", "B", "A>B (2) D B (2)>B")]
    public void AFolder_IsRenamedAndMoved_InTheOrderInWhichNothingClashes(string folder, string parent, string name, string steps)
    {
        var tree = Tree(
            [(Trash, MailStep.AtTheTop, "Deleted"), (2, MailStep.AtTheTop, "A"), (3, MailStep.AtTheTop, "B"), (4, MailStep.AtTheTop, "D"), (5, 4, "a")]);

        var planned = MailFolderSteps.Place(tree, tree.Folders.Single(place => place.Path == folder),
            tree.Folders.SingleOrDefault(place => place.Path == parent), name);

        string.Join(' ', planned.Select(step => step.Names is { } names ? $"{names.Was}>{names.Becomes}" : tree.At(step.Becomes)!.Path)).ShouldBe(steps);
    }

    [Fact]
    public void WhateverTheFolders_NothingClashesOnTheWay()
    {
        var random = new Random(20261231);
        foreach (var _ in Enumerable.Range(0, 2000))
        {
            // Names few enough to be taken often, and no two of one beside each other to begin with.
            var folders = Enumerable.Range(2, 8).Aggregate(
                new List<(int Id, int Parent, string Name)> { (Trash, MailStep.AtTheTop, "Deleted") },
                (made, id) =>
                {
                    var one = (Id: id, Parent: random.Next(3) == 0 ? MailStep.AtTheTop : made[random.Next(made.Count)].Id, Name: $"{"aAbBc"[random.Next(5)]}");
                    return made.Any(other => other.Parent == one.Parent && other.Name.Equals(one.Name, StringComparison.OrdinalIgnoreCase)) ? made : [.. made, one];
                });
            var tree = Tree(folders);
            var folder = tree.Folders.Where(place => place.Folder.Id != Trash).ElementAtOrDefault(random.Next(folders.Count - 1));
            var parent = tree.Folders.Prepend(null).ElementAt(random.Next(folders.Count + 1));
            var name = $"{"aAbBc"[random.Next(5)]}";
            if (folder is null || parent?.Upwards.Contains(folder) == true || MailFolderSteps.IsTaken(tree, parent, name, folder))
            {
                continue;
            }

            Reached(folders, folder.Folder.Id, MailFolderSteps.Place(tree, folder, parent, name)).ShouldBe((MailFolderSteps.NumberOf(parent), name));
            Reached(folders, folder.Folder.Id, MailFolderSteps.ThrowAway(tree, folder, tree.Deleted!)).Parent.ShouldBe(Trash);
        }
    }

    // Each step made as Outlook makes it, or refuses to.
    private static (int Parent, string Name) Reached(
        IReadOnlyList<(int Id, int Parent, string Name)> folders, int folder, IReadOnlyList<MailStep> steps) =>
        steps.Aggregate(
            folders.Where(one => one.Id == folder).Select(one => (one.Parent, one.Name)).Single(),
            (at, step) =>
            {
                (step.Names is { } names ? names.Was == at.Name : step.Was == at.Parent).ShouldBeTrue("a step has it where it is not");
                var next = step.Names is { } renamed ? (at.Parent, renamed.Becomes) : (step.Becomes, at.Name);
                folders.ShouldNotContain(one =>
                    one.Id != folder && one.Parent == next.Item1 && one.Name.Equals(next.Item2, StringComparison.OrdinalIgnoreCase));
                return next;
            });
}