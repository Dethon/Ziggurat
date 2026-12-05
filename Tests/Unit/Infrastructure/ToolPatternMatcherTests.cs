using Infrastructure.Utils;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class ToolPatternMatcherTests
{
    [Theory]
    [InlineData("mcp__server__Tool", "mcp__server__tool", true)] // case insensitive
    public void IsMatch_ExactPattern_MatchesCorrectly(string toolName, string pattern, bool expected)
    {
        var matcher = new ToolPatternMatcher([pattern]);
        matcher.IsMatch(toolName).ShouldBe(expected);
    }

    [Fact]
    public void IsMatch_MultiplePatterns_MatchesAny()
    {
        var matcher = new ToolPatternMatcher(["mcp__server1__*", "mcp__server2__SpecificTool"]);

        matcher.IsMatch("mcp__server1__AnyTool").ShouldBeTrue();
        matcher.IsMatch("mcp__server2__SpecificTool").ShouldBeTrue();
        matcher.IsMatch("mcp__server2__OtherTool").ShouldBeFalse();
        matcher.IsMatch("mcp__server3__Tool").ShouldBeFalse();
    }

    [Theory]
    [InlineData("mcp__mcp-library__FileSearch", "*__FileSearch", true)]
    [InlineData("mcp__server__OtherTool", "*__FileSearch", false)]
    public void IsMatch_ToolNameWildcard_MatchesToolFromAnySource(string toolName, string pattern, bool expected)
    {
        var matcher = new ToolPatternMatcher([pattern]);
        matcher.IsMatch(toolName).ShouldBe(expected);
    }
}