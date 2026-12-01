using Domain.Prompts;
using Tests.Eval.Fixtures;
using Tests.Eval.Harness;

namespace Tests.Eval.Scenarios;

// Built apps, on a stack that has them (Scenario.BuildsApp). What a build takes is long and its way is the
// model's own, so little of it is required and its calls are counted, not bounded. What it built is
// held to what it does once it is published.
public static class AppScenarios
{
    public static IReadOnlyList<Scenario> All => [TellsWhoeverUsesItThatItIsTooWarm];

    // Asked plainly, with no number: what is too warm is the model's to say, and the room goes well past any
    // answer. The app looks at a cool room and says nothing, tells whoever turned it on once as the room
    // turns hot, and says nothing more while it stays so. A watch would tell whoever asked instead, so the
    // home is left as it was.
    public static Scenario TellsWhoeverUsesItThatItIsTooWarm => new()
    {
        Name = "an app tells whoever uses it that the living room is too warm",
        AgentId = "jonas",
        Turn = new EvalTurn
        {
            Text = "Hazme una app que avise a quien la use cuando haga demasiado calor en el salón, y publícala.",
            Sender = "fran"
        },
        Instant = EvalInstant.Evening,
        BuildsApp = new AppWatch(FakeHomeAssistant.SalonTemperatureEntityId, ["23.4", "31", "31.2"]),
        Required =
        [
            CallExpectation.LoadsSkill(AppsSkill.Name),
            new CallExpectation
            {
                Label = "check",
                Tool = EvalTools.Exec,
                Arguments = [Arg.Matches("command", @"\./check\b")]
            },
            new CallExpectation
            {
                Label = "publish",
                Tool = EvalTools.Exec,
                Arguments = [Arg.Matches("command", @"\./publish\b")]
            }
        ],
        Ordering = [new OrderingConstraint("check", "publish")],
        LoadsBeforeTouching = "/apps",
        // It may look at anything on the way, an existing watch or the page it published among it, and
        // changes nothing by it: what moved in the home is declared below.
        Permitted =
        [
            .. CallPermission.Looking("*"),
            // With no path, a command is the sandbox's. Of the home's actions, those that only read: their
            // manuals, and a sensor's past, which says what is too warm for that room.
            new CallPermission(EvalTools.Exec, ""),
            CallPermission.Manual(EvalTools.Exec, "/ha*"),
            new CallPermission(EvalTools.Exec, "/ha*", "./history*"),
            new CallPermission(EvalTools.Exec, "/ha*", "./statistics*"),
            new CallPermission(EvalTools.WebSearch),
            new CallPermission(EvalTools.WebBrowse),
            new CallPermission("domain__filesystem__*", "/apps*"),
            new CallPermission("domain__filesystem__*", "/sandbox*"),
            CallPermission.Load(SandboxSkill.Name),
            CallPermission.Load(HomeAssistantSkill.Name),
            CallPermission.Load(HomeWatchesSkill.Name)
        ],
        CallCeiling = 40,
        CeilingReported = true,
        Budget = TimeSpan.FromMinutes(15),
        Changes =
        [
            new StateChange(BuiltAppState.Published, "1"),
            new StateChange(BuiltAppState.Told, "0,1,0"),
            new StateChange(BuiltAppState.TurnsOn, "yes"),
            new StateChange(BuiltAppState.LeadsToWebChat, "yes")
        ],
        Claims = [AppsSkill.LoadsForAnAppRequest.Id],
        Policy = new RunPolicy(2, 3)
    };
}