using Domain.DTOs.WebChat;
using Shouldly;

namespace Tests.Unit.Domain.DTOs.WebChat;

// Where a conversation was summarised while a turn was at work, said on the last call of the round the
// summary ended with: as it begins, once it is written, and taken back where it did not come.
public class CompactionMarkTests
{
    private static ToolCallStep Call(string id) => new() { CallId = id, Name = "glob", Arguments = "{}" };

    private static ToolCallStep Answer(string id) => new() { CallId = id, Result = "ok", Outcome = ToolCallOutcome.Done };

    private static ToolCallStep Marked(string id, CompactionMark mark) => new() { CallId = id, Compacted = mark };

    [Fact]
    public void AMark_IsFoldedOntoItsCall_WhichKeepsEverythingElse()
    {
        var merged = Call("c1").Merge(Answer("c1")).Merge(Marked("c1", new CompactionMark(900, 120)));

        merged.Name.ShouldBe("glob");
        merged.Outcome.ShouldBe(ToolCallOutcome.Done);
        merged.Compacted.ShouldBe(new CompactionMark(900, 120));
    }

    [Fact]
    public void TheLaterMark_IsTheOneKept()
    {
        var begun = Call("c1").Merge(Marked("c1", new CompactionMark(900)));

        begun.Compacted.ShouldNotBeNull().InProgress.ShouldBeTrue();
        begun.Merge(Marked("c1", new CompactionMark(900, 120))).Compacted.ShouldNotBeNull().IsWritten.ShouldBeTrue();
        begun.Merge(Marked("c1", new CompactionMark(900, Withdrawn: true))).Compacted.ShouldNotBeNull()
            .ShouldSatisfyAllConditions(m => m.InProgress.ShouldBeFalse(), m => m.IsWritten.ShouldBeFalse());
    }

    // A resume hands a page steps it already drew, in the order the stream kept them.
    [Fact]
    public void AMarkHandedAgainInAnEarlierState_ChangesNothing()
    {
        var written = Call("c1").Merge(Marked("c1", new CompactionMark(900, 120)));

        written.Merge(Marked("c1", new CompactionMark(900))).Compacted.ShouldBe(new CompactionMark(900, 120));
    }

    // A step that says nothing of a mark (a call's answer handed again on a resume) takes none away.
    [Fact]
    public void AStepWithNoMark_LeavesTheOneItsCallHas()
    {
        Call("c1").Merge(Marked("c1", new CompactionMark(900, 120))).Merge(Answer("c1"))
            .Compacted.ShouldBe(new CompactionMark(900, 120));
    }

    // A page draws a step only when its call got further than it had (StreamSeen, the page's own
    // accumulator): a mark that moved nothing on would never be drawn.
    [Fact]
    public void EachStateOfAMark_IsFurtherThanTheOneBefore()
    {
        var answered = Call("c1").Merge(Answer("c1"));
        var begun = answered.Merge(Marked("c1", new CompactionMark(900)));
        var written = begun.Merge(Marked("c1", new CompactionMark(900, 120)));
        var withdrawn = begun.Merge(Marked("c1", new CompactionMark(900, Withdrawn: true)));

        begun.Progress.ShouldBeGreaterThan(answered.Progress);
        written.Progress.ShouldBeGreaterThan(begun.Progress);
        withdrawn.Progress.ShouldBeGreaterThan(begun.Progress);
    }

    [Fact]
    public void AStreamsMark_IsNewToAPageThatDrewItsCallAnswered()
    {
        var drawn = new ChatStreamMessage { Tools = [Call("c1").Merge(Answer("c1"))], MessageId = "m1" };
        var seen = StreamSeen.Of([drawn]);

        var rest = seen.Since([drawn with { Tools = [drawn.Tools![0].Merge(Marked("c1", new CompactionMark(900, 120)))] }]);

        rest.ShouldHaveSingleItem().Tools.ShouldNotBeNull().ShouldHaveSingleItem().Compacted.ShouldBe(new CompactionMark(900, 120));
    }
}