using Domain.DTOs.WebChat;
using Shouldly;

namespace Tests.Unit.Domain.DTOs.WebChat;

// The errors a turn went on past, said on the call each came after.
public class ErrorsAfterTests
{
    private static readonly ToolCallStep _answered = new() { CallId = "c1", Name = "glob", Arguments = "{}", Result = "ok", Outcome = ToolCallOutcome.Done };

    private static ToolCallStep Failing(params string[] errors) => new() { CallId = "c1", ErrorsAfter = errors };

    [Fact]
    public void AnError_IsFoldedOntoItsCall_WhichKeepsEverythingElse()
    {
        var merged = _answered.Merge(Failing("overloaded")).Merge(Failing("still overloaded")).Merge(_answered);

        merged.ErrorsAfter.ShouldBe(["overloaded", "still overloaded"]);
        (merged.Name, merged.Outcome).ShouldBe(("glob", ToolCallOutcome.Done));
    }

    // A resume hands a page steps it already drew.
    [Fact]
    public void AnErrorHandedAgain_ChangesNothing()
    {
        var had = _answered.Merge(Failing("overloaded"));

        had.Merge(had).ErrorsAfter.ShouldBe(["overloaded"]);
        had.Merge(had).Progress.ShouldBe(had.Progress);
    }

    // A page draws a step only when its call got further than it had.
    [Fact]
    public void AnError_IsNewToAPageThatDrewItsCallAnswered()
    {
        var drawn = new ChatStreamMessage { Tools = [_answered], MessageId = "m1" };

        var rest = StreamSeen.Of([drawn]).Since([drawn with { Tools = [_answered.Merge(Failing("overloaded"))] }]);

        rest.ShouldHaveSingleItem().Tools.ShouldNotBeNull().ShouldHaveSingleItem().ErrorsAfter.ShouldBe(["overloaded"]);
    }
}