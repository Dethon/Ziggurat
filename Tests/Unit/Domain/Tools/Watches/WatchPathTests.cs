using Domain.Tools.Watches;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Watches;

public class WatchPathTests
{
    [Theory]
    [InlineData("", WatchNodeKind.Root, null)]
    [InlineData("laura-sugar-high", WatchNodeKind.WatchDir, "laura-sugar-high")]
    [InlineData("/laura-sugar-high/", WatchNodeKind.WatchDir, "laura-sugar-high")]
    [InlineData("laura-sugar-high/watch.json", WatchNodeKind.WatchFile, "laura-sugar-high")]
    [InlineData("laura-sugar-high/status.json", WatchNodeKind.StatusFile, "laura-sugar-high")]
    [InlineData("laura-sugar-high/other.json", WatchNodeKind.Unknown, null)]
    public void Parse_WatchShapes(string path, WatchNodeKind kind, string? id)
    {
        var n = WatchPath.Parse(path);
        n.Kind.ShouldBe(kind);
        n.Id.ShouldBe(id);
    }

    [Theory]
    [InlineData("low-at_night2", true)]
    [InlineData("my watch", false)]
    [InlineData("níquel", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AnId_IsASlug(string? id, bool valid) => WatchPath.IsValidId(id).ShouldBe(valid);

    [Fact]
    public void AnId_IsAtMostEightyCharacters()
    {
        WatchPath.IsValidId(new string('a', 80)).ShouldBeTrue();
        WatchPath.IsValidId(new string('a', 81)).ShouldBeFalse();
    }
}