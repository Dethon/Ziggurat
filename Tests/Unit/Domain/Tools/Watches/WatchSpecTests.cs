using System.Text.Json.Nodes;
using Domain.Tools.HomeAssistant.Vfs;
using Domain.Tools.Sugary.Watches;
using Domain.Tools.Watches;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Watches;

// The outer shape of a watch.json is one for both keepers: what each knows of its own triggers, conditions and
// effects is HaWatchesTests' and GlucoseWatchSpecTests'.
public class WatchSpecTests
{
    private const string Home = "home";
    private const string Glucose = "glucose";

    private static WatchSpec Parse(string keeper, string content) =>
        keeper == Home ? HaWatchSpec.Parse(content) : GlucoseWatchSpec.Parse(content);

    private static string Watch(string rest) =>
        $$"""{"triggers":[{"trigger":"glucose","below":70}],"effects":[{"kind":"prompt","prompt":"one"},{"kind":"prompt","prompt":"two"}]{{rest}}}""";

    [Theory]
    [InlineData(Home)]
    [InlineData(Glucose)]
    public void AFileGivingOnlyWhatItMust_ReadsBackWithEveryFieldItMayGive(string keeper)
    {
        var spec = Parse(keeper, Watch(""","name":"Low" """));

        spec.Prompts.ShouldBe(["one", "two"]);
        JsonNode.DeepEquals(JsonNode.Parse(spec.ToJson()), JsonNode.Parse("""
            {"name":"Low","triggers":[{"trigger":"glucose","below":70}],"conditions":[],
             "effects":[{"kind":"prompt","prompt":"one"},{"kind":"prompt","prompt":"two"}],
             "once":false,"enabled":true,"deliverTo":null,"userId":null}
            """)).ShouldBeTrue(spec.ToJson());
    }

    [Theory]
    [InlineData(Home)]
    [InlineData(Glucose)]
    public void EveryField_ReadsBackAsItWasWritten(string keeper)
    {
        var spec = Parse(keeper, Watch(
            ""","name":"Low","conditions":[{"condition":"time","after":"22:00:00"}],"once":true,"enabled":false,"deliverTo":["telegram","voice:office-01"],"userId":"fran" """));

        spec.Once.ShouldBeTrue();
        spec.Enabled.ShouldBeFalse();
        spec.DeliverTo.ShouldBe(["telegram", "voice:office-01"]);
        spec.UserId.ShouldBe("fran");
        Parse(keeper, spec.ToJson()).ToJson().ShouldBe(spec.ToJson());
        JsonNode.Parse(spec.ToJson())!["conditions"]!.AsArray().Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("nonsense", "watch.json is not valid JSON")]
    [InlineData("[]", "watch.json must be a JSON object")]
    [InlineData("""{"name":"Low","triggers":[{}],"effects":[{}],"cooldown":5}""", "unknown field 'cooldown'")]
    [InlineData("""{"name":" ","triggers":[{}],"effects":[{}]}""", "name is required")]
    [InlineData("""{"name":"Low","triggers":[],"effects":[{}]}""", "triggers must be a non-empty list")]
    [InlineData("""{"name":"Low","triggers":[{"trigger":"glucose","below":70}]}""", "effects must be a non-empty list")]
    [InlineData("""{"name":"Low","name":"High","triggers":[{}],"effects":[{}]}""", "'name'")]
    [InlineData("""{"name":"Low","triggers":[{"trigger":"glucose","below":70,"below":60}],"effects":[{}]}""", "'below'")]
    [InlineData("""{"name":"Low \ud83d","triggers":[{}],"effects":[{}]}""", "half of a character")]
    [InlineData("""{"name":"Low","triggers":[{"trigger":"glucose","below":70}],"effects":[{"kind":"prompt","prompt":"\ude00"}]}""", "half of a character")]
    [InlineData("""{"name":"Low","triggers":[{"\ud83d":1}],"effects":[{}]}""", "half of a character")]
    public void AFileThatIsNone_NamesWhatIsWrong_ForBothKeepers(string content, string says)
    {
        Should.Throw<WatchSpecException>(() => HaWatchSpec.Parse(content)).Message.ShouldContain(says);
        Should.Throw<WatchSpecException>(() => GlucoseWatchSpec.Parse(content)).Message.ShouldContain(says);
    }

    [Theory]
    [InlineData("\"conditions\":{}", "conditions must be a list")]
    [InlineData("\"once\":\"yes\"", "once must be true or false")]
    [InlineData("\"enabled\":1", "enabled must be true or false")]
    [InlineData("\"deliverTo\":\"telegram\"", "deliverTo must be a list of channel ids")]
    [InlineData("\"deliverTo\":[5]", "deliverTo must be a list of channel ids")]
    [InlineData("\"userId\":7", "userId must be a string")]
    public void AFieldOfTheWrongShape_IsNamed_ForBothKeepers(string field, string says)
    {
        var content = Watch($$""","name":"Low",{{field}}""");

        Should.Throw<WatchSpecException>(() => HaWatchSpec.Parse(content)).Message.ShouldContain(says);
        Should.Throw<WatchSpecException>(() => GlucoseWatchSpec.Parse(content)).Message.ShouldContain(says);
    }

    // A misspelt `insistent` was dropped without a word, and its alarm was said once instead of ringing.
    [Theory]
    [InlineData("""{"kind":"announce","text":"Low","target":{"all":true},"insistant":{}}""", "insistant", "text, target, insistent")]
    [InlineData("""{"kind":"prompt","prompt":"look","text":"Low"}""", "text", "kind, prompt")]
    public void AnEffectsFieldNobodyReads_IsNamedWithTheOnesThereAre_ForBothKeepers(string effect, string field, string fields)
    {
        var content = $$"""{"name":"Low","triggers":[{"trigger":"glucose","below":70}],"effects":[{"kind":"prompt","prompt":"one"},{{effect}}]}""";

        foreach (var keeper in new[] { Home, Glucose })
        {
            var said = Should.Throw<WatchSpecException>(() => Parse(keeper, content), keeper).Message;
            said.ShouldContain($"effects[1].{field}", customMessage: keeper);
            said.ShouldContain(fields, customMessage: keeper);
        }
    }
}