using System.Text.Json.Nodes;
using McpServerApps.Background;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// What comes from the runner is a stranger's word: how a run ended is one of the words the launcher has for
// it, since it is kept where an app's author reads it, and any other is no message at all.
public class ScriptMessageTests
{
    [Theory]
    [InlineData("done")]
    [InlineData("threw")]
    [InlineData("deadline")]
    [InlineData("memory")]
    [InlineData("output")]
    [InlineData("protocol")]
    [InlineData("died")]
    [InlineData("busy")]
    [InlineData("unstarted")]
    public void AnEndOfTheLaunchersWords_IsRead(string outcome) => EndOf(outcome).ShouldBe(outcome);

    [Theory]
    [InlineData("somebody's lunch")]
    [InlineData("DONE")]
    [InlineData("")]
    // This server's own words for a run the launcher had none for.
    [InlineData("lost")]
    [InlineData("unreachable")]
    public void AnEndInAnyOtherWords_IsNoMessage(string outcome) => EndOf(outcome).ShouldBeNull();

    private static string? EndOf(string outcome) =>
        (ScriptMessage.Read(new JsonObject { ["type"] = "end", ["outcome"] = outcome }) as ScriptMessage.End)?.Outcome;
}