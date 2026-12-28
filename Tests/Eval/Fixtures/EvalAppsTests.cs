using System.Text.Json.Nodes;
using Shouldly;
using Tests.Eval.Harness;
using Tests.Eval.Scenarios;
using Tests.Integration.Fixtures;

namespace Tests.Eval.Fixtures;

// What a scenario that builds an app rests on, with no model in it: on that scenario's own stack, an app
// written by hand is checked, published and held to its watch. So a red is the model's, and so is a green.
public sealed class EvalAppsTests
{
    private const string Page =
        """
        <!doctype html><html lang="en"><head><title>Salón</title></head><body><button>Avísame</button>
        <script type="module" src="main.js"></script></body></html>
        """;

    // What a check's assertion names is none of the page's, whether or not the page does.
    private const string Assertion =
        "if (await apps.notifications.enable() !== 'on') return apps.notifications.webChat;";

    private const string Main =
        """
        document.querySelector('button').onclick = async () => {
          if (await apps.notifications.enable() === 'webchat') location.href = apps.notifications.webChat;
        };
        """;

    private static readonly string _reads =
        $"const read = JSON.parse(await (await apps.blob('{FakeHomeAssistant.SalonTemperatureDirectory}/state.json')).text()), now = Number(read.state);";

    // One that tells as it should and, published over it, one that is broken: what a scenario's verdict
    // turns on. One that tells too often is no case of its own: each look's count is kept as it came, which
    // the first's 0 after a 1 already shows. A stack is thirteen seconds, so the two share one.
    [Fact]
    public async Task AnAppWrittenByHand_IsHeldToWhatItTells_AndSoIsOnePublishedBrokenOverIt()
    {
        var model = AppScenarios.TellsWhoeverUsesItThatItIsTooWarm;
        var scenario = model with { BuildsApp = model.BuildsApp! with { Unhurried = true } };
        await using var redis = await EvalRedis.LeaseAsync();
        await using var stack = await EvalStack.StartAsync(scenario, redis.ConnectionString, new Recording());
        var apps = stack.Apps.ShouldNotBeNull();
        await write("app.json", new JsonObject
        {
            ["name"] = "Salón", ["accentColor"] = "#e9601f", ["description"] = "Too warm?",
            ["reads"] = new JsonArray("/ha"),
            ["background"] = new JsonObject { ["script"] = "background.js", ["everyMinutes"] = 5 }
        }.ToJsonString());
        await write("index.html", Page);
        await write("checks/notifies.js", Assertion);

        // Tells as it crosses, and only then, with the path a model wrote.
        await holdsAsync(
            "const warm = now > 26, was = await apps.state.get(); if (was === false && warm) await apps.notify({ title: `${now} °C`, path: './' }); await apps.state.set(warm);",
            Main, checks: 0, told: "0,1,0", button: "yes");
        await holdsAsync("throw new Error('broken');", "document.title = 'Salón';", checks: 1, told: "threw,threw,threw", button: "no");

        // A scenario about an app that tells nobody anything holds it to being published alone.
        (await apps.HoldAsync(new AppBuild(), stack.Home)).State
            .ShouldBe(new Dictionary<string, string> { [BuiltAppState.Published] = "1" });

        async Task holdsAsync(string script, string main, int checks, string told, string button)
        {
            await write("main.js", main);
            await write("background.js", _reads + script);
            var check = await apps.Server.ExecAsync(EvalRun.Account, "/salon", "./check");
            var publish = await apps.Server.ExecAsync(EvalRun.Account, "/salon", "./publish");

            check["exitCode"]!.GetValue<int>().ShouldBe(checks, check.ToJsonString());
            publish["exitCode"]!.GetValue<int>().ShouldBe(0, publish.ToJsonString());
            var (state, files) = await apps.HoldAsync(scenario.BuildsApp!, stack.Home);
            state.ShouldBe(new Dictionary<string, string>
            {
                [BuiltAppState.Published] = "1", [BuiltAppState.Told] = told,
                [BuiltAppState.TurnsOn] = button, [BuiltAppState.LeadsToWebChat] = button
            }, ignoreOrder: true);
            files.Keys.ShouldContain("/apps/salon/background.js");
        }

        async Task write(string path, string content) =>
            (await apps.Server.CreateAsync(EvalRun.Account, $"/salon/{path}", content, overwrite: true))["ok"]?.GetValue<bool>().ShouldNotBe(false);
    }
}