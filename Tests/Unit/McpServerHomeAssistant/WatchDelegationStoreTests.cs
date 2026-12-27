using System.Text.Json.Nodes;
using Domain.Tools.HomeAssistant.Vfs;
using McpServerHomeAssistant.Services;
using Shouldly;
using Tests.Unit.Domain.HomeAssistant.Vfs;

namespace Tests.Unit.McpServerHomeAssistant;

public class WatchDelegationStoreTests
{
    // One that fired and turned itself off needs its agent no longer; one a person turned off may be turned on again.
    [Fact]
    public async Task AOneShotThatFired_IsListedAsSpent()
    {
        var home = new FakeHaClient();
        var watches = new HaWatches(() => home, TimeProvider.System);
        foreach (var id in new[] { "armed", "fired", "paused" })
        {
            await watches.WriteAsync(id, Once(enabled: id != "paused"), "jonas", null, null, CancellationToken.None);
        }

        home.Automations["assistant_watch_fired"].LastTriggered = DateTimeOffset.UtcNow;
        home.Automations["assistant_watch_fired"].IsOn = false;

        (await new WatchDelegationStore(watches).ListAsync(CancellationToken.None))
            .Where(kept => kept.Spent).Select(kept => kept.Id).ShouldBe(["fired"]);
    }

    private static HaWatchSpec Once(bool enabled) => HaWatchSpec.Parse(new JsonObject
    {
        ["name"] = "Wash",
        ["triggers"] = new JsonArray(new JsonObject { ["trigger"] = "state", ["entity_id"] = "sensor.washer" }),
        ["effects"] = new JsonArray(new JsonObject { ["kind"] = "prompt", ["prompt"] = "The wash is done." }),
        ["once"] = true,
        ["enabled"] = enabled
    }.ToJsonString());
}