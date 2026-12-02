using System.Text.Json.Nodes;
using Domain.Contracts;

namespace Domain.Tools.HomeAssistant.Vfs;

public static class HaActionResolver
{
    // Takes the entity, not its id: an every-entity action may be narrowed by an attribute the
    // entity's state carries (HaServiceDefinition.RequiresAttribute).
    public static IReadOnlyList<HaServiceDefinition> ServicesFor(
        HaEntityState entity, IReadOnlyList<HaServiceDefinition> services)
    {
        var classDomain = HaCatalog.ClassOf(entity.EntityId);
        return services
            .Where(s => Applies(s, entity, classDomain))
            .OrderBy(s => CommandName(s, classDomain), StringComparer.Ordinal)
            .ToList();
    }

    // The action-file name an entity's directory exposes for a service. A same-domain service keeps
    // its bare service name (`turn_on`); a service from ANOTHER domain that targets this entity
    // class (e.g. `music_assistant.play_media` on a `media_player`) is domain-qualified
    // (`music_assistant.play_media`) so it never collides with a same-named same-domain service
    // (`media_player.play_media` -> `play_media`). exec/read/info resolve back through the same
    // CommandName, so the qualified name round-trips.
    public static string CommandName(HaServiceDefinition svc, string classDomain) =>
        svc.AppliesToEveryEntity || svc.Domain.Equals(classDomain, StringComparison.Ordinal)
            ? svc.Service
            : $"{svc.Domain}.{svc.Service}";

    // A service applies to an entity when it declares itself for every entity (see
    // HaServiceDefinition.AppliesToEveryEntity), or is either:
    //  - a same-domain service that entity-targets this class (the original rule), or
    //  - a cross-domain service whose target EXPLICITLY names this class domain (e.g. Music
    //    Assistant's `music_assistant.play_media` targeting `media_player`). The explicit-name
    //    requirement keeps generic global services (`homeassistant.turn_on`, whose target accepts
    //    ANY entity) from flooding every entity directory.
    private static bool Applies(HaServiceDefinition svc, HaEntityState entity, string classDomain)
    {
        if (svc.AppliesToEveryEntity)
        {
            return svc.RequiresAttribute is null
                   || (entity.Attributes.TryGetValue(svc.RequiresAttribute, out var value) && value is not null);
        }
        var selectors = EntitySelectors(svc.Target)?.ToList();
        if (selectors is null)
        {
            return false;
        }
        var sameDomain = svc.Domain.Equals(classDomain, StringComparison.Ordinal);
        return selectors.Any(sel =>
                   (sameDomain ? SelectorAcceptsDomain(sel, classDomain) : SelectorNamesDomain(sel, classDomain))
                   && SelectorAdmits(sel, entity))
               && !RefusedByName(svc, entity);
    }

    // The two filters of a target selector Home Assistant enforces itself, so an action that fails
    // either one would be refused or skipped: the entity must support every bit of at least one
    // listed feature value (an entity whose state carries none supports none), and a service an
    // integration registers takes only that integration's entities. An unknown platform is not
    // narrowed by: a registry the catalog could not read must not take Music Assistant's actions off
    // every speaker. `device_class` is left alone — HA's UI filters on it, its services do not.
    private static bool SelectorAdmits(JsonNode? selector, HaEntityState entity) =>
        SupportsAnyFeature(selector?["supported_features"], entity)
        && (selector?["integration"] is not JsonValue integration
            || entity.Platform is null
            || integration.TryGetValue<string>(out var name) && name == entity.Platform);

    private static bool SupportsAnyFeature(JsonNode? required, HaEntityState entity)
    {
        var values = required switch
        {
            null => null,
            JsonArray array => array.ToList(),
            _ => [required]
        };
        if (values is null or [])
        {
            return true;
        }
        var supported = FeaturesOf(entity);
        // A value HA published as something other than a number (an unresolved enum name) is no
        // narrowing this side can check, so it admits rather than hiding a working action.
        return values.Any(v => v is not JsonValue value
                               || Bits(value) is not { } bits
                               || (supported & bits) == bits);
    }

    private static long FeaturesOf(HaEntityState entity) =>
        entity.Attributes.TryGetValue("supported_features", out var node) && node is JsonValue value
            ? Bits(value) ?? 0
            : 0;

    // A parsed number reads as any integer type; one built in code reads only as its own.
    private static long? Bits(JsonValue value) =>
        value.TryGetValue<long>(out var asLong) ? asLong
        : value.TryGetValue<int>(out var asInt) ? asInt
        : null;

    // What a published target cannot say. Evohome registers its system mode for every one of its
    // climate entities, but a zone refuses it at run time (its climate.py: only the controller sets
    // the system's mode) — and the controller is the one with no target temperature of its own.
    private const long TargetTemperatureFeature = 1;

    private static bool RefusedByName(HaServiceDefinition svc, HaEntityState entity) =>
        svc is { Domain: "evohome", Service: "set_system_mode" }
        && (FeaturesOf(entity) & TargetTemperatureFeature) != 0;

    // target == null  -> not entity-targeted, exclude.
    // target has no "entity" constraint we can read -> one permissive selector.
    // target.entity is a list of selector objects; a same-domain service is accepted by one with no
    // "domain" narrowing or a "domain" naming the entity's class, a cross-domain one only by a
    // selector that names the class — so it earns a directory slot only by naming it.
    private static IEnumerable<JsonNode?>? EntitySelectors(JsonNode? target)
    {
        if (target is null)
        {
            return null;
        }
        if (target["entity"] is not JsonNode entity)
        {
            // Entity-targeted but with no readable "entity" shape: a single permissive selector.
            return [null];
        }
        return entity as JsonArray ?? (IEnumerable<JsonNode?>)[entity.DeepClone()];
    }

    private static bool SelectorAcceptsDomain(JsonNode? selector, string classDomain) =>
        selector?["domain"] is not JsonNode domain || DomainMatches(domain, classDomain);

    private static bool SelectorNamesDomain(JsonNode? selector, string classDomain) =>
        selector?["domain"] is JsonNode domain && DomainMatches(domain, classDomain);

    private static bool DomainMatches(JsonNode domain, string classDomain) => domain switch
    {
        JsonArray arr => arr.Any(d => d?.GetValue<string>() == classDomain),
        JsonValue v => v.GetValue<string>() == classDomain,
        _ => false
    };
}