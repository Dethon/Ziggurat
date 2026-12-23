using Domain.Tools.Text;
using Shouldly;

namespace Tests.Unit.Domain.Text;

public class ClosestTextTests
{
    private const string Code = "def total(items):\n    # sums them\n    result = 0\n    for item in items:\n        result += item.price\n    return result\n";

    [Theory]
    // Indented otherwise.
    [InlineData("  result = 0\n  for item in items:", "lines 3-4:\n    result = 0\n    for item in items:")]
    // A word the file no longer has.
    [InlineData("        result += item.cost", "line 5:\n        result += item.price")]
    // The line numbers a read puts in front.
    [InlineData("4:     for item in items:\n5:         result += item.price", "lines 4-5:\n    for item in items:\n        result += item.price")]
    // Its first line is there and the rest was rewritten: shown from that line on, not up to it.
    [InlineData("    for item in items:\n        kept += item\n        stop", "lines 4-6:\n    for item in items:\n        result += item.price\n    return result")]
    // Blank lines around it are not part of what it looks like.
    [InlineData("\n\nreturn  result\n\n", "line 6:\n    return result")]
    public void ATextThatIsAlmostThere_IsShownAsTheFileHasIt(string sought, string expected) =>
        ClosestText.Hint(Code, sought).ShouldBe($"The closest text is at {expected}");

    [Fact]
    public void ATextDifferingOnlyInCase_IsShownAlone_NotItsWholeLine() =>
        ClosestText.Hint("one\nsay Hello World twice", "hello world").ShouldBe("The closest text is at line 2:\nHello World");

    [Fact]
    public void LineEndings_AreShownAsTheyAre() =>
        ClosestText.Hint("one two\r\nthree four\r\nfive", "one two\nthree four").ShouldBe("The closest text is at lines 1-2:\none two\r\nthree four");

    [Theory]
    [InlineData("nothing of the kind here")]
    [InlineData("return nothing")]
    [InlineData("});")]
    [InlineData("\n")]
    public void ATextNothingIsLike_HasNoHint(string sought) => ClosestText.Hint(Code, sought).ShouldBeNull();

    [Fact]
    public void ALongText_IsPlaced_AndNotRepeated()
    {
        var lines = Enumerable.Range(0, 300).Select(i => $"line number {i} of a long file").ToList();

        ClosestText.Hint(string.Join("\n", lines), string.Join("\n", lines.Skip(100).Take(100).Select(l => " " + l)))
            .ShouldBe("The closest text is at lines 101-200: read that part again and copy the text exactly.");
    }

    [Fact]
    public void ATextLongerThanTheFile_IsComparedWithAllOfIt() =>
        ClosestText.Hint("alpha beta", "alpha  beta\n\n\nand").ShouldBe("The closest text is at line 1:\nalpha beta");
}