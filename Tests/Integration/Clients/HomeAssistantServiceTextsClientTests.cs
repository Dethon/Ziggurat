using Infrastructure.Clients.HomeAssistant;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// What a service and its fields do is no longer in `/api/services`: Home Assistant serves the words
// as translations over the WebSocket, flat, one key per text. The client asks for English service
// texts of the domains named and keeps descriptions alone, grouped by service.
public class HomeAssistantServiceTextsClientTests
{
    private static HomeAssistantClient Client(FakeHomeAssistantSocket server) =>
        new(new HttpClient { BaseAddress = new Uri(server.BaseUrl + "/") }, FakeHomeAssistantSocket.ValidToken);

    [Fact]
    public async Task ListServiceTextsAsync_ReadsEachServicesDescription_AndItsFields()
    {
        await using var server = await FakeHomeAssistantSocket.StartAsync();
        server.ServiceTranslations["component.evohome.services.set_zone_override.name"] = "Set zone override";
        server.ServiceTranslations["component.evohome.services.set_zone_override.description"] = "Overrides a zone's setpoint.";
        server.ServiceTranslations["component.evohome.services.set_zone_override.fields.duration.name"] = "Duration";
        server.ServiceTranslations["component.evohome.services.set_zone_override.fields.duration.description"] =
            "If 0 the change is until the next scheduled setpoint.";
        server.ServiceTranslations["component.climate.services.turn_off.description"] = "Turns off a thermostat.";
        server.ServiceTranslations["component.light.services.turn_on.description"] = "Not asked for.";

        var texts = await Client(server).ListServiceTextsAsync(["evohome", "climate"]);

        server.LastTranslationsRequest!["category"]!.GetValue<string>().ShouldBe("services");
        server.LastTranslationsRequest["language"]!.GetValue<string>().ShouldBe("en");
        texts.Keys.ShouldBe(["evohome.set_zone_override", "climate.turn_off"], ignoreOrder: true);
        var zone = texts["evohome.set_zone_override"];
        zone.Description.ShouldBe("Overrides a zone's setpoint.");
        zone.Fields.ShouldBe(new Dictionary<string, string>
        {
            ["duration"] = "If 0 the change is until the next scheduled setpoint."
        });
        texts["climate.turn_off"].Fields.ShouldBeEmpty();
    }

    [Fact]
    public async Task ListServiceTextsAsync_NoDomains_AsksNothing()
    {
        await using var server = await FakeHomeAssistantSocket.StartAsync();

        var texts = await Client(server).ListServiceTextsAsync([]);

        texts.ShouldBeEmpty();
        server.AuthCount.ShouldBe(0);
    }
}