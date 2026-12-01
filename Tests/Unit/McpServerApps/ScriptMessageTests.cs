using System.Text.Json;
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
        (ScriptMessage.Read(new JsonObject { ["type"] = "end", ["outcome"] = outcome }.ToJsonString()) as ScriptMessage.End)?.Outcome;

    // Replaced, two keys may be one, which is no reason to end the run rather than refuse the call.
    [Theory]
    [InlineData("""{"\ud83c":1,"\ud83d":2}""")]
    [InlineData("""{"\ud83c":1,"\ufffd":2}""")]
    [InlineData("""{"deep":[{"\ud83c":1,"\ud83d":2}]}""")]
    public void HalvesOfCharactersAsKeys_CutTheCallAlone(string args) =>
        ScriptMessage.Read($$"""{"type":"call","id":1,"name":"read","args":{{args}}}""")
            .ShouldBe(new ScriptMessage.Call(1, "read", Args: null, Cut: true));

    [Fact]
    public void TheSameKeyTwice_IsNoJson() =>
        Should.Throw<JsonException>(() => ScriptMessage.Read("""{"type":"call","id":1,"name":"read","args":{"a":1,"a":2}}"""));

    // A time that is none is no reason to lose the end it came with.
    [Theory]
    [InlineData("""{"type":"end","outcome":"done","ms":1234}""", 1234)]
    [InlineData("""{"type":"end","outcome":"done","ms":0}""", 0)]
    [InlineData("""{"type":"end","outcome":"busy"}""", null)]
    [InlineData("""{"type":"end","outcome":"done","ms":-1}""", null)]
    [InlineData("""{"type":"end","outcome":"done","ms":"1234"}""", null)]
    [InlineData("""{"type":"end","outcome":"done","ms":1.5}""", null)]
    [InlineData("""{"type":"end","outcome":"done","ms":9223372036854775807}""", null)]
    public void HowLongAScriptRan_IsAWholeNumberOfMilliseconds(string said, int? ms) =>
        ScriptMessage.Read(said).ShouldBeOfType<ScriptMessage.End>().Took
            .ShouldBe(ms is { } known ? TimeSpan.FromMilliseconds(known) : null);

    // Half of a character is replaced where a message is only kept, and marks a call, whose arguments are then
    // not what the script sent. A whole pair, and a backslash before what only looks like one, are neither.
    [Theory]
    [InlineData("""a \ud83d""", """a \ufffd""")]
    [InlineData("""\uDE00 b""", """\ufffd b""")]
    [InlineData("""\ud83d\ud83d\ude00""", """\ufffd\ud83d\ude00""")]
    [InlineData("""\ude00\ud83d""", """\ufffd\ufffd""")]
    [InlineData("""\ud83d\n""", """\ufffd\n""")]
    [InlineData("""\\\ud83d""", """\\\ufffd""")]
    [InlineData("""\ud83d\ude00""", null)]
    [InlineData("""\\ud83d""", null)]
    [InlineData("""\ud7ff\ue000 \u00e9 ud83d""", null)]
    public void HalfACharacter_IsFoundHoweverItIsSpelled(string json, string? replaced)
    {
        HalfCharacters.Replaced(json).ShouldBe(replaced ?? json);
        HalfCharacters.In(json).ShouldBe(replaced is not null);

        var call = ScriptMessage.Read($$$"""{"type":"call","id":1,"name":"read","args":{"a":"{{{json}}}"}}""").ShouldBeOfType<ScriptMessage.Call>();
        call.Cut.ShouldBe(replaced is not null);
        var text = JsonNode.Parse($"\"{replaced ?? json}\"")!.GetValue<string>();
        call.Args?["a"]!.GetValue<string>().ShouldBe(text);
        (call.Args is null).ShouldBe(call.Cut, "what a cut call sent is not what it has now");
        ScriptMessage.Read($$"""{"type":"log","level":"log","text":"{{json}}"}""").ShouldBeOfType<ScriptMessage.Log>()
            .Entry.Text.ShouldBe(text);
    }
}