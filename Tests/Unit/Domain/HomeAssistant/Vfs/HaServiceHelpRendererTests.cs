using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Tools.HomeAssistant.Vfs;
using Shouldly;
using static Tests.Unit.Domain.HomeAssistant.Vfs.FakeHaClient;

namespace Tests.Unit.Domain.HomeAssistant.Vfs;

public class HaServiceHelpRendererTests
{
    private static HaServiceField Field(string? desc, bool required, JsonNode? selector) =>
        new() { Description = desc, Required = required, Selector = selector };

    // Home Assistant takes a step or the word `any`: a location's latitude is written with it.
    [Theory]
    [InlineData("""{"number":{"min":-90,"max":90,"step":"any"}}""", "FLOAT -90-90")]
    [InlineData("""{"number":{"min":0,"max":1,"step":0.1}}""", "FLOAT 0-1")]
    [InlineData("""{"number":{"min":0,"max":10,"step":2}}""", "INT 0-10")]
    public void TypeOf_ANumber_IsWholeUnlessItsStepIsNot(string selector, string type) =>
        HaServiceHelpRenderer.TypeOf(JsonNode.Parse(selector)).ShouldBe(type);

    [Fact]
    public void Render_HeaderFieldsAndTypes()
    {
        var svc = Service("light", "turn_on", AnyEntityTarget(),
            ("brightness_pct", Field("Brightness", false, JsonNode.Parse("""{"number":{"min":1,"max":100}}"""))),
            ("flash", Field(null, false, JsonNode.Parse("""{"select":{"options":["short","long"]}}"""))));

        var help = HaServiceHelpRenderer.Render(Entity("light.kitchen", "off"), svc);

        help.ShouldContain("turn_on — call light.turn_on on light.kitchen");
        help.ShouldContain("--brightness_pct");
        help.ShouldContain("1-100");
        help.ShouldContain("--flash");
        help.ShouldContain("short");
    }

    [Fact]
    public void Render_NoFields_SaysNoArguments()
    {
        HaServiceHelpRenderer.Render(Entity("light.kitchen", "off"), Service("light", "toggle", AnyEntityTarget()))
            .ShouldContain("(no arguments)");
    }

    [Fact]
    public void Render_AreaSelector_FlagsSlugType()
    {
        var svc = Service("vacuum", "clean_segment", AnyEntityTarget(),
            ("cleaning_area_id", Field("Area to clean", true, JsonNode.Parse("""{"area":{}}"""))));

        var help = HaServiceHelpRenderer.Render(Entity("vacuum.roborock", "docked"), svc);

        help.ShouldContain("--cleaning_area_id");
        help.ShouldContain("AREA_ID");
        help.ShouldContain("slug");
        // The one moment the model reliably looks is this help line, so it says where the slug
        // is read from — armed runs showed the prompt's own version of the rule skipped one run
        // in three, the model passing a slugified synonym of the user's words instead.
        help.ShouldContain("setup index");
        help.ShouldContain("never derived");
    }

    [Fact]
    public void Render_ObjectSelector_SaysTextOrJson()
    {
        var svc = Service("music_assistant", "play_media", AnyEntityTarget(),
            ("media_id", Field(null, true, JsonNode.Parse("""{"object":{"multiple":false}}"""))));

        HaServiceHelpRenderer.Render(Entity("media_player.office", "idle"), svc).ShouldContain("TEXT or JSON");
    }

    // The radiator's turn showed what a bare TEXT costs: `--duration TEXT` sent the model guessing
    // at a format and computing "07:13" by hand. A duration says its shape and HA's own example.
    [Fact]
    public void Render_DurationSelector_SaysItsShape_AndTheExample()
    {
        var svc = Service("evohome", "set_zone_override", AnyEntityTarget(),
            ("duration", new HaServiceField
            {
                Description = "If 0 the change is until the next scheduled setpoint.",
                Example = JsonValue.Create("02:15"),
                Selector = JsonNode.Parse("""{"duration":{"enable_second":false}}""")
            }));

        var help = HaServiceHelpRenderer.Render(Entity("climate.hab_fran", "heat"), svc);

        help.ShouldContain("--duration  DURATION HH:MM  If 0 the change is until the next scheduled setpoint.  e.g. 02:15");
    }

    // A state selector takes one of the entity's own states or attribute values — the radiator's
    // `--hvac_mode` takes `off` or `heat`, an air conditioner's five more. The help says this
    // entity's, from the list its state carries, where it used to say TEXT.
    [Theory]
    [InlineData("""{"state":{"hide_states":["unavailable","unknown"]}}""", "climate.hab_fran", "hvac_modes", "ONE OF [off,heat]")]
    [InlineData("""{"state":{"attribute":"preset_mode"}}""", "climate.hab_fran", "preset_modes", "ONE OF [off,heat]")]
    [InlineData("""{"state":{"attribute":"source"}}""", "media_player.office", "source_list", "ONE OF [off,heat]")]
    public void Render_StateSelector_ListsTheEntitysOwnChoices(string selector, string entityId, string listAttribute, string expected)
    {
        var svc = Service("climate", "set_hvac_mode", AnyEntityTarget(),
            ("value", Field(null, true, JsonNode.Parse(selector))));
        var entity = Entity(entityId, "heat", (listAttribute, new JsonArray("off", "heat")));

        HaServiceHelpRenderer.Render(entity, svc).ShouldContain($"--value  {expected}  (required)");
    }

    [Fact]
    public void Render_StateSelector_WithNoListOnTheEntity_SaysText()
    {
        var svc = Service("climate", "set_hvac_mode", AnyEntityTarget(),
            ("hvac_mode", Field(null, true, JsonNode.Parse("""{"state":{}}"""))));

        HaServiceHelpRenderer.Render(Entity("climate.bare", "off"), svc).ShouldContain("--hvac_mode  TEXT  (required)");
    }

    // Two helps run in one command used to run together ("TEXTset_zone_override"): a help ends
    // its last line the way any command's output does.
    [Fact]
    public void Render_EndsWithANewline()
    {
        HaServiceHelpRenderer.Render(Entity("light.kitchen", "off"), Service("light", "toggle", AnyEntityTarget()))
            .ShouldEndWith("\n");
    }
}