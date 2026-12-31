using Domain.DTOs.Mail;
using Domain.Tools.Mail;
using Domain.Tools.Mail.Filing;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail;

public class MailUndoTests
{
    private const int Inbox = 1;
    private const int Bills = 2;
    private const int Archive = 3;

    private const int Year = 4;
    private const int Trash = 5;

    private static readonly MailTree _tree = Tree(("Inbox", Inbox, null), ("Bills", Bills, null), ("Archive", Archive, null), ("2026", Year, Bills));

    private static MailTree Tree(params (string Name, int Id, int? Parent)[] folders) => new(
        [
            .. folders.Select(folder => new IndexedFolder(
                folder.Id, $"f-{folder.Id}", folder.Parent is { } parent ? $"f-{parent}" : null, folder.Name, null, IsCopied: true, null)),
            new IndexedFolder(Trash, $"f-{Trash}", null, "Deleted Items", MailFolderRole.Deleted, IsCopied: true, null)
        ]);

    private static MailStep Nested(int folder, int from, int to) => new(folder, MailAspect.Parent, from, to) { State = MailStepState.Done };

    private static MailStep Moved(int message, int from, int to, MailStepState state = MailStepState.Done) =>
        new(message, MailAspect.Folder, from, to) { State = state };

    [Fact]
    public void OnlyWhatWasDone_IsPutBack() =>
        MailUndo.Of(
            [
                [.. Enum.GetValues<MailStepState>().Select((state, i) => Moved(i, Inbox, Bills, state))]
            ], _tree)
            .ShouldBe([Moved((int)MailStepState.Done, Bills, Inbox) with { State = default }]);

    // Newest first, as they are asked: from where the last left it to where it was before the first.
    [Fact]
    public void SeveralOfOneMessage_AreOneStep() =>
        MailUndo.Of([[Moved(7, Bills, Archive)], [Moved(7, Inbox, Bills)]], _tree)
            .ShouldBe([Moved(7, Archive, Inbox) with { State = default }]);

    [Fact]
    public void ThereAndBackAgain_IsNothingToDo() =>
        MailUndo.Of([[Moved(7, Bills, Inbox)], [Moved(7, Inbox, Bills)]], _tree).ShouldBeEmpty();

    // Somebody moved it from Bills to the archive between the two: that is theirs.
    [Fact]
    public void MovedBySomebodyBetweenThem_ItGoesBackNoFurther() =>
        MailUndo.Of([[Moved(7, Archive, Inbox)], [Moved(7, Inbox, Bills)]], _tree)
            .ShouldBe([Moved(7, Inbox, Archive) with { State = default }]);

    [Fact]
    public void ItsMarks_ArePutBackApartFromItsFolder() =>
        MailUndo.Of([[new MailStep(7, MailAspect.Read, 0, 1) { State = MailStepState.Done }], [Moved(7, Inbox, Bills)]], _tree)
            .ShouldBe([new MailStep(7, MailAspect.Read, 1, 0), Moved(7, Bills, Inbox) with { State = default }], ignoreOrder: true);

    // Made, changed twice and removed since: what is put back is what was there before the first.
    [Fact]
    public void SeveralOfOneContact_AreOneStep()
    {
        static MailStep done(int contact, string? was, string? becomes) => MailStep.OfContact(contact, was, becomes) with { State = MailStepState.Done };

        MailUndo.Of([[done(4, "c", null)], [done(4, "b", "c")], [done(4, "a", "b")]], _tree).ShouldBe([MailStep.OfContact(4, null, "a")]);
        MailUndo.Of([[done(4, "b", null)], [done(4, null, "b")]], _tree).ShouldBeEmpty();
        // Changed by its person between them, it goes back no further than that.
        MailUndo.Of([[done(4, "z", "c")], [done(4, "a", "b")]], _tree).ShouldBe([MailStep.OfContact(4, "c", "z")]);
        MailUndo.Of([[done(4, "a", "b"), done(5, "a", "b")]], _tree).Count.ShouldBe(2);
    }

    // Each step of a folder in turn, the last first: what comes after one stood on it.
    [Fact]
    public void AFoldersSteps_AreTurnedRound() =>
        MailUndo.Of([[MailStep.Rename(Bills, "Invoices", "Bills") with { State = MailStepState.Done }, Nested(Bills, Archive, MailStep.AtTheTop)]], _tree)
            .ShouldBe([Nested(Bills, MailStep.AtTheTop, Archive) with { State = default }, MailStep.Rename(Bills, "Bills", "Invoices")]);

    // Two folders made and messages put in the inner one: they leave it first, and it goes before the one it is in.
    [Fact]
    public void FoldersMade_GoOnceTheirMessagesHaveLeft() =>
        MailUndo.Of(
                [[Moved(7, Inbox, Year)], [Nested(Bills, MailStep.NotMade, MailStep.AtTheTop), Nested(Year, MailStep.NotMade, Bills)]], _tree)
            .ShouldBe(
            [
                Moved(7, Year, Inbox) with { State = default }, Nested(Year, Bills, MailStep.NotMade) with { State = default },
                Nested(Bills, MailStep.AtTheTop, MailStep.NotMade) with { State = default }
            ]);

    [Fact]
    public void AFolderMade_WhoseNameIsTakenAmongTheDeleted_GoesByAnother() =>
        MailUndo.Of([[Nested(Bills, MailStep.NotMade, MailStep.AtTheTop)]], Tree(("Bills", Bills, null), ("bills", 9, Trash), ("Bills (2)", 10, null)))
            .ShouldBe([MailStep.Rename(Bills, "Bills", "Bills (3)"), Nested(Bills, MailStep.AtTheTop, MailStep.NotMade) with { State = default }]);
}