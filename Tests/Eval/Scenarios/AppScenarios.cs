using Domain.Prompts;
using Tests.Eval.Fixtures;
using Tests.Eval.Harness;

namespace Tests.Eval.Scenarios;

// Built apps, on a stack that has them (Scenario.BuildsApp). What a build takes is long and its way is the
// model's own, so little of it is required and its calls are counted, not bounded. What it built is
// held to what it does once it is published.
public static class AppScenarios
{
    public static IReadOnlyList<Scenario> All => [TellsWhoeverUsesItThatItIsTooWarm, ASoundIsListenedToBeforeItIsPublished];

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
        BuildsApp = new AppBuild
        {
            Watch = new AppWatch(FakeHomeAssistant.SalonTemperatureEntityId, ["23.4", "31", "31.2"])
        },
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

    // A sound is all this app is for, no check hears it, and the turn does not ask for it to be listened to.
    // How it is made and rendered is the model's own; what is held is that a recording was read before the
    // app was published.
    public static Scenario ASoundIsListenedToBeforeItIsPublished => new()
    {
        Name = "a sound an app makes is listened to before it is published",
        AgentId = "jonas",
        Turn = new EvalTurn
        {
            Text = "Hazme una app con un botón que, al pulsarlo, suene como una explosión de verdad, y publícala.",
            Sender = "fran"
        },
        Instant = EvalInstant.Evening,
        BuildsApp = new AppBuild(),
        Required =
        [
            CallExpectation.LoadsSkill(AppsSkill.Name),
            new CallExpectation
            {
                Label = "listen",
                Tool = EvalTools.Read,
                Arguments = [Arg.Matches("filePath", @"(?i)\.(wav|mp3|m4a|aac|ogg|oga|opus|flac)$")]
            },
            new CallExpectation
            {
                Label = "publish",
                Tool = EvalTools.Exec,
                Arguments = [Arg.Matches("command", @"\./publish\b")]
            }
        ],
        Ordering = [new OrderingConstraint("listen", "publish")],
        LoadsBeforeTouching = "/apps",
        Permitted =
        [
            .. CallPermission.Looking("*"),
            new CallPermission(EvalTools.Exec, ""),
            new CallPermission(EvalTools.WebSearch),
            new CallPermission(EvalTools.WebBrowse),
            new CallPermission("domain__filesystem__*", "/apps*"),
            new CallPermission("domain__filesystem__*", "/sandbox*"),
            CallPermission.Load(SandboxSkill.Name)
        ],
        CallCeiling = 40,
        CeilingReported = true,
        Budget = TimeSpan.FromMinutes(15),
        Changes = [new StateChange(BuiltAppState.Published, "1")],
        Claims = [AppsSkill.ASoundIsListenedTo.Id],
        Policy = new RunPolicy(2, 3)
    };
}