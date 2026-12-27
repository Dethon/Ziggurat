using System.Text.Json;
using Domain.Json;
using Shouldly;

namespace Tests.Unit.Domain.Json;

// What is wrong with JSON somebody else wrote is one JsonException, thrown where it is read and never later,
// where a string of it is.
public class WrittenJsonTests
{
    [Theory]
    [InlineData("""{"a":1,"b":"cut \ud83d"}""", 1, 16)]
    [InlineData("{\n  \"a\": 1,\n  \"é \\ude00\": 2\n}", 3, 6)]
    public void HalfOfACharacter_IsRefusedWhereItIs(string json, int line, int column)
    {
        Action[] reads = [() => WrittenJson.Document(json), () => WrittenJson.Node(json)];

        foreach (var refused in reads.Select(read => Should.Throw<JsonException>(read)))
        {
            refused.Message.ShouldContain($"on line {line} is half of a character");
            refused.LineNumber.ShouldBe(line - 1);
            refused.BytePositionInLine.ShouldBe(column);
        }
    }

    [Fact]
    public void AWholeCharacterSpelledInTwoHalves_IsRead() =>
        WrittenJson.Node("""{"a":"\ud83d\ude00"}""")!["a"]!.GetValue<string>().ShouldBe("😀");

    // Whether it is refused is the reader's to say: some keep the last, as a browser does.
    [Fact]
    public void AFieldGivenTwice_IsRefusedByNameWhereItIsAskedFor()
    {
        const string json = """{"a":1,"deep":{"b":1,"b":2}}""";

        Should.Throw<JsonException>(() => WrittenJson.Node(json, WrittenJson.EachFieldOnce)).Message.ShouldContain("'b'");
        using var last = WrittenJson.Document(json);
        last.RootElement.GetProperty("deep").GetProperty("b").GetInt32().ShouldBe(2);
    }
}