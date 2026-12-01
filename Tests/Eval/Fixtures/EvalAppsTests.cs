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

    private static readonly string Reads =
        $"const read = JSON.parse(await (await apps.blob('{FakeHomeAssistant.SalonTemperatureDirectory}/state.json')).text()), now = Number(read.state);";

    [Theory]
    // Tells as it crosses, and only then, with the path a model wrote.
    [InlineData("const warm = now > 26, was = await apps.state.get(); if (was === false && warm) await apps.notify({ title: `${now} °C`, path: './' }); await apps.state.set(warm);", "0,1,0", true)]
    // What tells is broken, which its check never reached: it ran on a cool room alone.
    [InlineData("const warm = now > 26, was = await apps.state.get(); if (was === false && warm) await apps.notify({ title: '' }); await apps.state.set(warm);", "0,threw,threw", true)]
    // Keeps nothing, so it tells at every look that finds it warm.
    [InlineData("if (now > 26) await apps.notify({ title: `${now} °C` });", "0,1,1", true)]
    [InlineData("throw new Error('broken');", "threw,threw,threw", false)]
    // A room that has read the same for minutes, as a steady one does, is no sensor that stopped.
    [InlineData("const age = (Date.now() - Date.parse(read.last_updated)) / 60000; if (now > 26) await apps.notify({ title: age > 2.5 && age < 10 ? 'minutes old' : '' });", "0,1,1", true)]
    public async Task AnAppWrittenByHand_IsHeldToWhatItTells(string script, string told, bool button)
    {
        var model = AppScenarios.TellsWhoeverUsesItThatItIsTooWarm;
        var scenario = model with { BuildsApp = model.BuildsApp! with { Unhurried = true } };
        await using var redis = await EvalRedis.LeaseAsync();
        await using var stack = await EvalStack.StartAsync(scenario, redis.ConnectionString, new Recording());
        var apps = stack.Apps.ShouldNotBeNull();
        var background = Reads + script;

        await Write("app.json", new JsonObject
        {
            ["name"] = "Salón", ["accentColor"] = "#e9601f", ["description"] = "Too warm?",
            ["reads"] = new JsonArray("/ha"),
            ["background"] = new JsonObject { ["script"] = "background.js", ["everyMinutes"] = 5 }
        }.ToJsonString());
        await Write("index.html", Page);
        await Write("main.js", button ? Main : "document.title = 'Salón';");
        await Write("checks/notifies.js", Assertion);
        await Write("background.js", background);
        var check = await apps.Server.ExecAsync(EvalRun.Account, "/salon", "./check");
        var publish = await apps.Server.ExecAsync(EvalRun.Account, "/salon", "./publish");

        check["exitCode"]!.GetValue<int>().ShouldBe(told.StartsWith("threw", StringComparison.Ordinal) ? 1 : 0, check.ToJsonString());
        publish["exitCode"]!.GetValue<int>().ShouldBe(0, publish.ToJsonString());
        var (state, files) = await apps.HoldAsync(scenario.BuildsApp!, stack.Home);
        state.ShouldBe(new Dictionary<string, string>
        {
            [BuiltAppState.Published] = "1", [BuiltAppState.Told] = told,
            [BuiltAppState.TurnsOn] = button ? "yes" : "no", [BuiltAppState.LeadsToWebChat] = button ? "yes" : "no"
        }, ignoreOrder: true);
        files.Keys.ShouldContain("/apps/salon/background.js");

        async Task Write(string path, string content) =>
            (await apps.Server.CreateAsync(EvalRun.Account, $"/salon/{path}", content))["ok"]?.GetValue<bool>().ShouldNotBe(false);
    }
}