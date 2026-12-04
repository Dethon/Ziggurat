using System.Net;
using System.Text.Json.Nodes;
using McpServerApps.Background;
using Shouldly;
using Tests.Integration.Fixtures;
using Xunit.Abstractions;

namespace Tests.Integration.AppsRunner;

// What a person picks in an app's page, as its background script reads it: their own, as it is when asked
// for, and only read. It outlasts their notifications, and goes once they have lost the app.
[Collection(AppsRunnerLanes.Checks)]
public class AppsBackgroundSettingsTests(AppsRunnerContainer container, ITestOutputHelper output)
    : AppsBackgroundDriver(container, output)
{
    private const string TellsWhatWasPicked =
        "await apps.notify({ title: 'Picked', body: JSON.stringify(await apps.settings.get()) });";

    // The same app and reading, and a level each: only the person whose level it is past is told.
    [Fact]
    public async Task TwoPeople_WithLevelsOfTheirOwn_AreEachHeldToTheirs()
    {
        await using var server = await RunningAsync(
            """
            const { low } = (await apps.settings.get()) ?? { low: 0 };
            if (85 < low) await apps.notify({ title: 'Low', body: `under ${low}` });
            """);
        var host = Share(server);
        var (hers, his) = (server.SessionFor(AppsServer.Her, host), server.SessionFor(AppsServer.Him, host));
        await TurnOnAsync(server, host, hers, "her-phone");
        await TurnOnAsync(server, host, his, "his-phone");
        await PickAsync(server, host, """{"low":70}""", hers);
        await PickAsync(server, host, """{"low":90}""", his);

        await PassAsync(_interval);

        Runner.Runs.ShouldBe(2);
        Told().ShouldBe([("his-phone", "under 90")]);

        await PickAsync(server, host, """{"low":86}""", hers);
        await PickAsync(server, host, """{"low":80}""", his);
        await PassAsync(_interval);

        Told().Skip(1).ShouldBe([("her-phone", "under 86")]);
    }

    // It is asked for as none, and gives the script no way to change it, by the library or around it.
    [Fact]
    public async Task AScript_OnlyReadsThem()
    {
        await using var server = await RunningAsync(
            """
            const seen = [JSON.stringify(await apps.settings.get()), Object.keys(apps.settings).join()];
            for (const [name, args] of [['settings.set', { json: '1' }], ['set', 1], ['settings.get', { person: 'user-him' }]]) {
              try { seen.push(JSON.stringify(await call(name, args))); } catch (error) { seen.push(error.errorCode); }
            }
            await apps.notify({ title: 'Seen', body: seen.join(' ') });
            """);
        var host = Share(server);
        var his = server.SessionFor(AppsServer.Him, host);
        await PickAsync(server, host, "\"his\"", his);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "null get permission_denied permission_denied null")]);
        (await PickedAsync(server, host, his)).ShouldBe("\"his\"");
    }

    // A person picks a level once: turning the app's notifications off, and on again later, keeps it.
    [Fact]
    public async Task TurningNotificationsOff_AndOnAgain_KeepsWhatTheyPicked()
    {
        await using var server = await RunningAsync(TellsWhatWasPicked);
        var host = Share(server);
        var his = server.SessionFor(AppsServer.Him, host);
        await PickAsync(server, host, "\"before any\"", his);
        await TurnOnAsync(server, host, his, "his-phone");
        await PassAsync(_interval);

        await TurnOffAsync(server, host, his);
        await PassAsync(_interval);
        (await PickedAsync(server, host, his)).ShouldBe("\"before any\"");
        await TurnOnAsync(server, host, his, "his-phone");
        await PassAsync(_interval);

        Told().ShouldBe([("his-phone", "\"before any\""), ("his-phone", "\"before any\"")]);
    }

    public enum FoundBy
    {
        ARun,
        ASend
    }

    // However it is found, losing the app takes what they picked with it, and nobody else's.
    [Theory]
    [InlineData(FoundBy.ARun)]
    [InlineData(FoundBy.ASend)]
    public async Task LosingTheApp_ForgetsWhatTheyPicked_AndNobodyElses(FoundBy how)
    {
        var lost = false;
        AppsServer? running = null;
        Runner.FromRunner = said =>
        {
            if (how == FoundBy.ASend && !lost && said.Contains("\"notify\""))
            {
                lost = true;
                running!.Spaces.Unshare(AppsServer.Her.TenantId);
            }

            return Task.CompletedTask;
        };
        await using var server = running = await RunningAsync(TellsWhatWasPicked);
        var host = Share(server);
        var (hers, his) = (server.SessionFor(AppsServer.Her, host), server.SessionFor(AppsServer.Him, host));
        await PickAsync(server, host, "\"hers\"", hers);
        await PickAsync(server, host, "\"his\"", his);
        await TurnOnAsync(server, host, his, "his-phone");
        if (how == FoundBy.ARun)
        {
            server.Spaces.Unshare(AppsServer.Her.TenantId);
        }

        await PassAsync(_interval);

        Runner.Runs.ShouldBe(how == FoundBy.ARun ? 0 : 1);
        Told().ShouldBeEmpty();
        var kept = await File.ReadAllTextAsync(server.Store.ViewerSettingsFile(await AppAsync(server)));
        kept.ShouldContain("hers");
        kept.ShouldNotContain("his");
    }

    private static async Task PickAsync(AppsServer server, string host, string json, string session) =>
        (await server.PostAsync(host, "/_settings/set", json, session)).StatusCode.ShouldBe(HttpStatusCode.OK);

    private static async Task<string> PickedAsync(AppsServer server, string host, string session) =>
        JsonNode.Parse(await (await server.PostAsync(host, "/_settings/get", "{}", session)).Content.ReadAsStringAsync())!
            ["value"]?.ToJsonString() ?? "null";
}