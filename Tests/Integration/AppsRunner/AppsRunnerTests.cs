using System.Text.Json.Nodes;
using Shouldly;

namespace Tests.Integration.AppsRunner;

// The runner's connection, against its real image: what a script may do, what ends it, and that nothing
// one does reaches another.
[Collection(AppsRunnerLanes.Protocol)]
public class AppsRunnerTests(AppsRunnerContainer runner)
{
    [Fact]
    public async Task AScriptsCalls_AreAnsweredByWhoeverSentIt_AndItsEndIsSaid()
    {
        var (end, run) = await ScriptRun.ToItsEndAsync(runner.Address,
            """
            const reading = await call('read', { filePath: '/ha/sensor.freezer/state.json' });
            console.log('freezer', reading.celsius);
            """,
            answer: (name, args) => name == "read" && args!["filePath"]!.GetValue<string>() == "/ha/sensor.freezer/state.json"
                ? new JsonObject { ["celsius"] = -12 }
                : null);

        end["outcome"]!.GetValue<string>().ShouldBe("done");
        run.Logs.ShouldBe(["freezer -12"]);
    }

    // One at a time, held by the launcher whatever its caller does: nothing of one script's is there to be
    // read, or ended in its place, while another runs.
    [Fact]
    public async Task ASecondRun_IsRefusedAsBusy_AndTheFirstGoesOn_UntilItsOwnEnd()
    {
        await using var first = await ScriptRun.StartAsync(runner.Address, "console.log(await call('wait', {}));");
        (await first.NextAsync())!["type"]!.GetValue<string>().ShouldBe("call");

        var (refused, second) = await ScriptRun.ToItsEndAsync(runner.Address, "console.log('ran');");

        refused["outcome"]!.GetValue<string>().ShouldBe("busy");
        second.Logs.ShouldBeEmpty();
        await first.SendAsync(new JsonObject { ["type"] = "answer", ["id"] = 1, ["value"] = "still here" });
        (await first.EndAsync())["outcome"]!.GetValue<string>().ShouldBe("done");
        first.Logs.ShouldBe(["still here"]);
        (await ScriptRun.NextToItsEndAsync(runner.Address, "console.log('next');")).Run.Logs.ShouldBe(["next"]);
    }
}