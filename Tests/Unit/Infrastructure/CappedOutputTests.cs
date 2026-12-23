using System.Text;
using Infrastructure.Clients.Bash;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// The same cases as the launcher's own (sandbox-runtime/src/output.rs): the two cap a command's output alike.
public class CappedOutputTests
{
    [Theory]
    [InlineData(8, "star\n[38 bytes left out here]\nend!", "star", "t of a long build, the failure at its ", "end!")]
    [InlineData(4, "fi\n[10 bytes left out here]\nst", "first and last")]
    [InlineData(6, "ab\n[6 bytes left out here]\nyz", "abñ--ñyz")]
    public void OverTheCap_TheStartAndTheEndAreKept_WithWhatWasLeftOutBetween(int cap, string expected, params string[] chunks)
    {
        var output = Written(cap, chunks);

        output.Truncated.ShouldBeTrue();
        output.ToString().ShouldBe(expected);
    }

    [Fact]
    public void ExactlyAtTheCap_NothingIsLeftOut_EvenWhereTheHalvesMeetInsideACharacter()
    {
        var output = Written(6, "abñ", "cd");

        output.Truncated.ShouldBeFalse();
        output.ToString().ShouldBe("abñcd");
    }

    [Fact]
    public void TheEnd_IsTheLastOfManyChunks()
    {
        var output = Written(10, [.. Enumerable.Range(0, 100).Select(i => $"{i:00} ")]);

        output.Truncated.ShouldBeTrue();
        output.ToString().ShouldBe("00 01\n[290 bytes left out here]\n8 99 ");
    }

    private static CappedOutput Written(int cap, params string[] chunks)
    {
        var output = new CappedOutput(cap);
        chunks.ToList().ForEach(chunk => output.Push(Encoding.UTF8.GetBytes(chunk)));
        return output;
    }
}