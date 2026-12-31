using Domain.DTOs.Mail;
using Domain.Tools.Mail.Filing;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail;

public class MailUndoTests
{
    private const int Inbox = 1;
    private const int Bills = 2;
    private const int Archive = 3;

    private static MailStep Moved(int message, int from, int to, MailStepState state = MailStepState.Done) =>
        new(message, MailAspect.Folder, from, to) { State = state };

    [Fact]
    public void OnlyWhatWasDone_IsPutBack() =>
        MailUndo.Of(
            [
                [.. Enum.GetValues<MailStepState>().Select((state, i) => Moved(i, Inbox, Bills, state))]
            ])
            .ShouldBe([Moved((int)MailStepState.Done, Bills, Inbox) with { State = default }]);

    // Newest first, as they are asked: from where the last left it to where it was before the first.
    [Fact]
    public void SeveralOfOneMessage_AreOneStep() =>
        MailUndo.Of([[Moved(7, Bills, Archive)], [Moved(7, Inbox, Bills)]])
            .ShouldBe([Moved(7, Archive, Inbox) with { State = default }]);

    [Fact]
    public void ThereAndBackAgain_IsNothingToDo() =>
        MailUndo.Of([[Moved(7, Bills, Inbox)], [Moved(7, Inbox, Bills)]]).ShouldBeEmpty();

    // Somebody moved it from Bills to the archive between the two: that is theirs.
    [Fact]
    public void MovedBySomebodyBetweenThem_ItGoesBackNoFurther() =>
        MailUndo.Of([[Moved(7, Archive, Inbox)], [Moved(7, Inbox, Bills)]])
            .ShouldBe([Moved(7, Inbox, Archive) with { State = default }]);

    [Fact]
    public void ItsMarks_ArePutBackApartFromItsFolder() =>
        MailUndo.Of([[new MailStep(7, MailAspect.Read, 0, 1) { State = MailStepState.Done }], [Moved(7, Inbox, Bills)]])
            .ShouldBe([new MailStep(7, MailAspect.Read, 1, 0), Moved(7, Bills, Inbox) with { State = default }], ignoreOrder: true);
}