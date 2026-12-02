using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Tools.HomeAssistant.Vfs;
using Shouldly;
using static Tests.Unit.Domain.HomeAssistant.Vfs.FakeHaClient;

namespace Tests.Unit.Domain.HomeAssistant.Vfs;

public class HaActionResolverTests
{
    private static readonly List<HaServiceDefinition> _services =
    [
        Service("light", "turn_on", AnyEntityTarget()),
        Service("light", "toggle", DomainTarget("light")),
        Service("light", "no_target", null),                 // not entity-targeted
        Service("vacuum", "start", DomainTarget("vacuum")),  // wrong class domain
        Service("homeassistant", "restart", null)
    ];

    [Fact]
    public void ServicesFor_ReturnsClassDomainTargetedServices_Sorted()
    {
        var result = HaActionResolver.ServicesFor(Entity("light.kitchen", "off"), _services)
            .Select(s => s.Service).ToList();
        result.ShouldBe(["toggle", "turn_on"]);
    }

    [Fact]
    public void ServicesFor_ReadOnlyEntity_ReturnsEmpty()
    {
        // sensor has no class-domain entity-targeted services here.
        HaActionResolver.ServicesFor(Entity("sensor.salon_temp", "off"), _services).ShouldBeEmpty();
    }

    [Fact]
    public void ServicesFor_IncludesCrossDomainService_ThatExplicitlyTargetsThisClass()
    {
        // Music Assistant augments media_player entities with `music_assistant.play_media`
        // (a different domain that explicitly targets `media_player`). It must be exposed
        // alongside the same-domain `media_player.play_media`, while a generic global service
        // (`homeassistant.turn_on`, target = any entity) stays excluded so directories aren't flooded.
        var services = new List<HaServiceDefinition>
        {
            Service("media_player", "play_media", DomainTarget("media_player")),
            Service("music_assistant", "play_media", DomainTarget("media_player")),
            Service("homeassistant", "turn_on", AnyEntityTarget())
        };

        var names = HaActionResolver.ServicesFor(Entity("media_player.office", "off"), services)
            .Select(s => HaActionResolver.CommandName(s, "media_player")).ToList();

        names.ShouldContain("music_assistant.play_media");
        names.ShouldContain("play_media");
        names.ShouldNotContain("turn_on");
    }
}
public class HaActionResolverEveryEntityTests
{
    private static readonly HaServiceDefinition _history = new()
    {
        Domain = "homeassistant",
        Service = "history",
        AppliesToEveryEntity = true
    };

    // The generic `homeassistant.*` services are kept out of every directory because their target
    // accepts anything; an action that declares itself for every entity is the one exception, and
    // it reaches the read-only classes too.
    [Fact]
    public void ServicesFor_AnEveryEntityAction_AppearsInEveryClass_UnderItsBareName()
    {
        List<HaServiceDefinition> services =
        [
            Service("light", "turn_on", DomainTarget("light")),
            Service("homeassistant", "restart", null),
            _history
        ];

        HaActionResolver.ServicesFor(Entity("sensor.glucose", "off"), services).ShouldBe([_history]);
        HaActionResolver.ServicesFor(Entity("light.kitchen", "off"), services)
            .Select(s => HaActionResolver.CommandName(s, "light"))
            .ShouldBe(["history", "turn_on"]);
    }
}
public class HaActionResolverRequiredAttributeTests
{
    private static readonly HaServiceDefinition _statistics = new()
    {
        Domain = "homeassistant",
        Service = "statistics",
        AppliesToEveryEntity = true,
        RequiresAttribute = "state_class"
    };

    // Long-term statistics exist only for a sensor whose state carries a state_class, so the action
    // that reads them is offered to exactly those — an every-entity action narrowed by attribute.
    [Fact]
    public void ServicesFor_ARequiredAttribute_AdmitsOnlyTheEntitiesCarryingIt()
    {
        List<HaServiceDefinition> services = [_statistics];
        var measured = Entity("sensor.temperature", "21", ("state_class", JsonValue.Create("measurement")));
        var bare = Entity("sensor.glucose", "94");
        var light = Entity("light.kitchen", "off", ("state_class", JsonValue.Create("measurement")));

        HaActionResolver.ServicesFor(measured, services).ShouldBe([_statistics]);
        HaActionResolver.ServicesFor(bare, services).ShouldBeEmpty();
        HaActionResolver.ServicesFor(light, services).ShouldBe([_statistics]);
        HaActionResolver.CommandName(_statistics, "sensor").ShouldBe("statistics");
    }

    // Carrying the attribute means having a value for it: a `state_class: null` is no state_class.
    [Fact]
    public void ServicesFor_ARequiredAttributeWithANullValue_DoesNotCount()
    {
        var nulled = Entity("sensor.glucose", "94", ("state_class", null));

        HaActionResolver.ServicesFor(nulled, [_statistics]).ShouldBeEmpty();
    }
}// A directory offers only the actions Home Assistant would carry out on that entity. HA enforces two
// of a target selector's filters itself: `supported_features` (the entity must support every bit of
// at least one listed value) and `integration` (the service is its platform's, registered for that
// platform's entities alone). Offering past them put an air conditioner's fan, swing and vane
// actions in every radiator's directory and the radiators' Evohome overrides in every air
// conditioner's, and the model, its first call taken without effect, went down that list.
public class HaActionResolverTargetFilterTests
{
    // Shapes as Home Assistant 2026.11 publishes them.
    private static readonly List<HaServiceDefinition> _climate =
    [
        Service("climate", "turn_off", Target("""{"domain":["climate"],"supported_features":[128]}""")),
        Service("climate", "set_hvac_mode", Target("""{"domain":["climate"]}""")),
        Service("climate", "set_temperature", Target("""{"domain":["climate"],"supported_features":[1,2]}""")),
        Service("climate", "set_fan_mode", Target("""{"domain":["climate"],"supported_features":[8]}""")),
        Service("climate", "set_swing_mode", Target("""{"domain":["climate"],"supported_features":[32]}""")),
        Service("evohome", "set_zone_override", Target("""{"integration":"evohome","domain":["climate"],"supported_features":[1]}""")),
        Service("evohome", "set_system_mode", Target("""{"integration":"evohome","domain":["climate"]}""")),
        Service("melcloud", "set_vane_vertical", Target("""{"integration":"melcloud","domain":["climate"]}"""))
    ];

    // supported_features 401 = target temperature, preset, turn off, turn on.
    private static readonly HaEntityState _radiator = Features("climate.hab_fran", 401) with { Platform = "evohome" };

    // 937 = target temperature, fan mode, swing mode, turn off, turn on, horizontal swing.
    private static readonly HaEntityState _airConditioner = Features("climate.fran_s_office", 937) with { Platform = "melcloud" };

    // 400 = preset, turn off, turn on: Evohome's controller has no target temperature of its own.
    private static readonly HaEntityState _controller = Features("climate.home", 400) with { Platform = "evohome" };

    [Fact]
    public void ServicesFor_ARadiator_OffersItsOwnActions_AndNoneOfTheAirConditioners()
    {
        Names(_radiator).ShouldBe(["evohome.set_zone_override", "set_hvac_mode", "set_temperature", "turn_off"]);
    }

    [Fact]
    public void ServicesFor_AnAirConditioner_OffersItsOwnActions_AndNoneOfTheRadiators()
    {
        Names(_airConditioner).ShouldBe(
            ["melcloud.set_vane_vertical", "set_fan_mode", "set_hvac_mode", "set_swing_mode", "set_temperature", "turn_off"]);
    }

    // Evohome registers its system mode for every one of its climate entities, but only the
    // controller takes it — a zone refuses it at run time. Nothing in the published target says so,
    // so the resolver knows it by name.
    [Fact]
    public void ServicesFor_EvohomesSystemMode_IsTheControllersAlone()
    {
        Names(_controller).ShouldBe(["evohome.set_system_mode", "set_hvac_mode", "turn_off"]);
        Names(_radiator).ShouldNotContain("evohome.set_system_mode");
    }

    // A feature value names bits that must all be set; any one listed value is enough.
    [Fact]
    public void ServicesFor_AFeatureValue_NeedsEveryOneOfItsBits()
    {
        List<HaServiceDefinition> services = [Service("climate", "toggle", Target("""{"domain":["climate"],"supported_features":[384]}"""))];

        HaActionResolver.ServicesFor(Features("climate.both", 384), services).ShouldHaveSingleItem();
        HaActionResolver.ServicesFor(Features("climate.off_only", 128), services).ShouldBeEmpty();
    }

    // An empty list names no feature to require, so it narrows nothing.
    [Fact]
    public void ServicesFor_AnEmptyFeatureList_DoesNotNarrow()
    {
        List<HaServiceDefinition> services = [Service("climate", "toggle", Target("""{"domain":["climate"],"supported_features":[]}"""))];

        HaActionResolver.ServicesFor(Features("climate.any", 0), services).ShouldHaveSingleItem();
    }

    // An entity whose state carries no supported_features supports none.
    [Fact]
    public void ServicesFor_NoSupportedFeatures_AdmitsOnlyUnfilteredActions()
    {
        Names(Entity("climate.bare", "off") with { Platform = "generic_thermostat" }).ShouldBe(["set_hvac_mode"]);
    }

    // The platform comes from the entity registry. One the catalog could not read is unknown, not
    // "none": a failed registry read must not take Music Assistant's actions off every speaker.
    [Fact]
    public void ServicesFor_AnUnknownPlatform_DoesNotNarrowByIntegration()
    {
        Names(Features("climate.unread", 401)).ShouldContain("evohome.set_zone_override");
        Names(Features("climate.unread", 401)).ShouldContain("melcloud.set_vane_vertical");
    }

    private static IReadOnlyList<string> Names(HaEntityState entity) =>
        HaActionResolver.ServicesFor(entity, _climate)
            .Select(s => HaActionResolver.CommandName(s, "climate"))
            .ToList();

    private static HaEntityState Features(string id, int features) =>
        Entity(id, "heat", ("supported_features", JsonValue.Create(features)));

    private static JsonNode Target(string selector) => JsonNode.Parse($$"""{"entity":[{{selector}}]}""")!;
}