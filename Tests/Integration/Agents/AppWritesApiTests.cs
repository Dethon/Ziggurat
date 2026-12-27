using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
using Domain.Tools;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

// A built app's writes, as the apps server forwards them to the agent beside its reads: the app (id,
// building agent, the origin's writes), the viewer's `apps` assertion, and the operation's arguments. A
// run is one action file run as the viewer through the building agent's mounts, as the bridge runs one for
// a sandbox script: one bare action of the words it was given, never a command line.
public sealed class AppWritesApiTests
{
    private static readonly AppCallScope _lightsApp = new() { Id = "abc123", Agent = "jonas", Writes = ["/ha/light.*/turn_*"] };

    private static readonly string _her = TestAssertions.Of(SugaryServer.Her, AppChannels.Apps);

    // The action runs on the mount as the viewer, its words each one word however they are spelled, and
    // the answer is the bridge's own: what the action printed and how it ended.
    [Fact]
    public async Task ARunOfACoveredAction_RunsAsTheViewer_AndAnswersTheActionsResult()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));

        var answer = await JsonAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp, Run("/ha/light.kitchen/turn_on",
            "brightness=50", "x; rm -rf /"), _her));

        answer["stdout"]!.GetValue<string>().ShouldBe("light.kitchen: turn_on\n");
        answer["stderr"]!.GetValue<string>().ShouldBe("");
        answer["exitCode"]!.GetValue<int>().ShouldBe(0);
        ha.Ran.ShouldBe([$"{SugaryServer.Her.UserId} on {AppChannels.Apps}: light.kitchen ./turn_on brightness=50 'x; rm -rf /'"]);
    }

    // A pattern naming a mount point alone covers everything under it, an action at the mount's own root
    // too (`/timers/dismiss`'s shape); an action that ends badly is still the action's answer, its exit code
    // what the app reads.
    [Fact]
    public async Task AMountPointAlone_CoversEveryActionUnderIt_AndAFailingActionIsItsOwnAnswer()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));
        var app = _lightsApp with { Writes = ["/ha"] };

        (await JsonAsync(agent.CallAsync(AppCalls.Operations.Run, app, Run("/ha/lock.front/unlock"), _her)))
            ["exitCode"]!.GetValue<int>().ShouldBe(0);
        (await JsonAsync(agent.CallAsync(AppCalls.Operations.Run, app, Run("/ha/turn_off"), _her)))
            ["exitCode"]!.GetValue<int>().ShouldBe(0);
        var unknown = await JsonAsync(agent.CallAsync(AppCalls.Operations.Run, app, Run("/ha/lock.front/explode"), _her));

        unknown["exitCode"]!.GetValue<int>().ShouldBe(127);
        unknown["stderr"]!.GetValue<string>().ShouldContain("explode");
    }

    // An app writes only where its patterns say, as written: a path no pattern covers, though the agent
    // mounts it and could run it, is refused with the permission envelope, and nothing runs.
    [Theory]
    [InlineData("/ha/lock.front/unlock")]
    [InlineData("/ha/light.kitchen/blink")]
    [InlineData("/ha/LIGHT.kitchen/turn_on")]
    public async Task ARunNoPatternCovers_IsRefusedWithThePermissionEnvelope(string path)
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));

        await RefusedAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp, Run(path), _her),
            ToolError.Codes.PermissionDenied, "/ha/light.*/turn_*");
        await RefusedAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp with { Writes = [] }, Run("/ha/light.kitchen/turn_on"), _her),
            ToolError.Codes.PermissionDenied, "no writes");
        ha.Ran.ShouldBeEmpty();
    }

    // A run is as unasked as the agent's own exec would be: its whitelist decides, as the approval client
    // would, and an agent not offered exec at all runs nothing — a check's mocked run alike.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunTheBuildingAgentWouldAskAbout_IsRefusedWithThePermissionEnvelope(bool byCheck)
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(
            Jonas(ha.Endpoint) with { WhitelistPatterns = ["domain__filesystem__glob"] },
            Jonas(ha.Endpoint) with { Id = "nabu", Name = "Nabu", EnabledFeatures = ["filesystem.glob"] });
        var run = Run("/ha/light.kitchen/turn_on");

        await RefusedAsync(WriteAsync(agent, AppCalls.Operations.Run, _lightsApp, run, byCheck), ToolError.Codes.PermissionDenied, "exec");
        await RefusedAsync(WriteAsync(agent, AppCalls.Operations.Run, _lightsApp with { Agent = "nabu" }, run, byCheck),
            ToolError.Codes.PermissionDenied, "exec");
        ha.Ran.ShouldBeEmpty();
    }

    // What a run takes is the action's path and its words, each a string: anything else is the app's own
    // invalid argument, and a path that climbs, doubles a slash or names no action by itself never reaches a
    // pattern, since `**` would cover it.
    private static readonly (string Arguments, string Named)[] _malformed =
    [
        ("""{}""", "path"),
        ("""{"path":7}""", "path"),
        ("""{"path":"/ha/light.kitchen/turn_on","args":"brightness=50"}""", "args"),
        ("""{"path":"/ha/light.kitchen/turn_on","args":[50]}""", "args"),
        ("""{"path":"/ha/light.kitchen/turn_on","args":[null]}""", "args"),
        ("""{"path":"ha/light.kitchen/turn_on"}""", "ha/light.kitchen/turn_on"),
        ("""{"path":"/ha/light.kitchen/../lock.front/unlock"}""", ".."),
        ("""{"path":"/ha/./light.kitchen/turn_on"}""", "/ha/./light.kitchen/turn_on"),
        ("""{"path":"/ha//light.kitchen/turn_on"}""", "/ha//light.kitchen/turn_on"),
        ("""{"path":"/ha"}""", "/ha"),
        ("""{"path":"/ha/light.kitchen/turn_on now"}""", "turn_on now"),
    ];

    // One home and one agent for every shape: a refusal runs nothing, so the next finds what the first did.
    [Fact]
    public async Task ARunOfTheWrongShape_IsTheCallersInvalidArgument()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));

        foreach (var (arguments, named) in _malformed)
        {
            var refused = await RefusedAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp with { Writes = ["/ha/**"] },
                JsonNode.Parse(arguments)!.AsObject(), _her), ToolError.Codes.InvalidArgument, named);

            refused["retryable"]!.GetValue<bool>().ShouldBeFalse(arguments);
            ha.Ran.ShouldBeEmpty(arguments);
        }
    }

    // A household server the agent names, set up and not connected, is unavailable rather than missing: the
    // run is worth asking again once it is back, and then runs.
    [Fact]
    public async Task ARunOnAnOfflineOwnServersMount_AnswersTheUnavailableEnvelope()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        var households = new AgentHouseholds();
        households.Add(SugaryServer.Her.TenantId, [Jonas("kit-home")], null, ownServers: ["kit-home"]);
        var online = new Dictionary<string, string>();
        await using var agent = await AppCallsAgent.StartAsync(households, online: online);

        var refused = await RefusedAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp, Run("/ha/light.kitchen/turn_on"), _her),
            ToolError.Codes.TransientDependency, "kit-home");
        refused["retryable"]!.GetValue<bool>().ShouldBeTrue();

        online["kit-home"] = ha.Endpoint;
        (await JsonAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp, Run("/ha/light.kitchen/turn_on"), _her)))
            ["exitCode"]!.GetValue<int>().ShouldBe(0);
    }

    // The household decides whether the agent acts for the viewer, as for a read: a suspended household
    // writes nothing, nor does a member an owner disabled, and a standing that cannot be read is unchecked.
    [Fact]
    public async Task ASuspendedHouseholdOrADisabledMember_WritesNothing()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        var households = new AgentHouseholds();
        households.Add(SugaryServer.Her.TenantId, Jonas(ha.Endpoint));
        await using var agent = await AppCallsAgent.StartAsync(households);
        var run = Run("/ha/light.kitchen/turn_on");

        households.Change(SugaryServer.Her.TenantId, h => h with { Suspended = true });
        await RefusedAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp, run, _her), ToolError.Codes.PermissionDenied, "suspended");

        households.Change(SugaryServer.Her.TenantId, h => h with { Suspended = false, DisabledPeople = [SugaryServer.Her.UserId] });
        await RefusedAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp, run, _her), ToolError.Codes.PermissionDenied, "disabled");

        households.Unreadable = true;
        await RefusedAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp, run, _her),
            ToolError.Codes.TransientDependency, "could not be read");
        ha.Ran.ShouldBeEmpty();
    }

    // A check presses every button its page has, once a viewport, so its run is judged as a real one is — the
    // action file there, exec offered and unasked on its directory — then run nowhere: answered as an action
    // that printed nothing and ended well, and said to be mocked, with nothing reaching the home.
    [Fact]
    public async Task ACheck_RunsNothing_AnsweredAsAnActionThatEndedWellAndMocked()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));

        var ran = await MockedAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp, Run("/ha/light.kitchen/turn_on", "brightness=50"),
            assertion: null, callToken: TestCheckCalls.Of(SugaryServer.Her)));

        ran["stdout"]!.GetValue<string>().ShouldBe("");
        ran["stderr"]!.GetValue<string>().ShouldBe("");
        ran["exitCode"]!.GetValue<int>().ShouldBe(0);
        ha.Ran.ShouldBeEmpty();
    }

    // A check's run is mocked whatever its words are, as the real run takes them: each word stays one word however
    // it is spelled — punctuation a shell would act on, JSON, nothing at all, a quote, a line break — so a check
    // never refuses a press its page's real run would make.
    [Fact]
    public async Task ACheck_MocksARunWhateverItsWords()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));

        var ran = await MockedAsync(agent.CallAsync(AppCalls.Operations.Run, _lightsApp,
            Run("/ha/light.kitchen/turn_on", "x; rm -rf /", """{"brightness":50}""", "", "it's", "two\nlines"),
            assertion: null, callToken: TestCheckCalls.Of(SugaryServer.Her)));

        ran["exitCode"]!.GetValue<int>().ShouldBe(0);
        ha.Ran.ShouldBeEmpty();
    }

    // A check's file writes are each judged as the tool's own call would be and then made nowhere: answered
    // with the tool's own success shape and `mocked: true`, on the paths the page asked in, the edit's
    // replacements counted on the file as it is (its old text spanning lines, as the disk holds it), and the
    // mount as it was.
    [Fact]
    public async Task ACheck_CreatesEditsRemovesAndMovesNothing_AnsweredAsTheToolWouldBeAndMocked()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "milk\neggs\n" });
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint));
        var app = _lightsApp with { Writes = ["/notes"] };
        var check = TestCheckCalls.Of(SugaryServer.Her);

        var created = await MockedAsync(agent.CallAsync(AppCalls.Operations.Create, app,
            new JsonObject { ["filePath"] = "/notes/b.md", ["content"] = "one\ntwo" }, assertion: null, callToken: check));
        var edited = await MockedAsync(agent.CallAsync(AppCalls.Operations.Edit, app, new JsonObject
        {
            ["filePath"] = "/notes/a.md",
            ["edits"] = new JsonArray(new JsonObject { ["oldString"] = "milk\neggs", ["newString"] = "bread" })
        }, assertion: null, callToken: check));
        var removed = await MockedAsync(agent.CallAsync(AppCalls.Operations.Remove, app,
            new JsonObject { ["path"] = "/notes/a.md" }, assertion: null, callToken: check));
        var moved = await MockedAsync(agent.CallAsync(AppCalls.Operations.Move, app,
            new JsonObject { ["sourcePath"] = "/notes/a.md", ["destinationPath"] = "/notes/c.md" }, assertion: null, callToken: check));

        created["status"]!.GetValue<string>().ShouldBe("created");
        created["filePath"]!.GetValue<string>().ShouldBe("/notes/b.md");
        created["size"]!.GetValue<string>().ShouldBe("7B");
        created["lines"]!.GetValue<int>().ShouldBe(2);
        edited["filePath"]!.GetValue<string>().ShouldBe("/notes/a.md");
        edited["totalOccurrencesReplaced"]!.GetValue<int>().ShouldBe(1);
        edited["edits"]!.AsArray().ShouldHaveSingleItem()!["occurrencesReplaced"]!.GetValue<int>().ShouldBe(1);
        removed["originalPath"]!.GetValue<string>().ShouldBe("/notes/a.md");
        removed["trashPath"]!.GetValue<string>().ShouldBe("");
        moved["status"]!.GetValue<string>().ShouldBe("ok");
        moved["source"]!.GetValue<string>().ShouldBe("/notes/a.md");
        moved["destination"]!.GetValue<string>().ShouldBe("/notes/c.md");
        System.IO.Directory.GetFileSystemEntries(notes.Directory).ShouldBe([Path.Combine(notes.Directory, "a.md")]);
        (await File.ReadAllTextAsync(Path.Combine(notes.Directory, "a.md"))).ShouldBe("milk\neggs\n");
    }

    // The other four writes are each the file tool's own call, by the tool's own arguments, answered with
    // the tool's own result on the paths the page asked in, and the mount changes as the tool would change
    // it, as the viewer.
    [Fact]
    public async Task ACreateEditMoveAndRemove_EachChangesTheMountAsTheToolWould_AndAnswersTheToolsResult()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["lists/shopping.md"] = "milk\n" });
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint));
        var app = _lightsApp with { Writes = ["/notes/lists/**"] };
        string onDisk(string path) => Path.Combine(notes.Directory, path);

        var created = await JsonAsync(agent.CallAsync(AppCalls.Operations.Create, app,
            new JsonObject { ["filePath"] = "/notes/lists/todo.md", ["content"] = "eggs\n" }, _her));
        created["filePath"]!.GetValue<string>().ShouldBe("/notes/lists/todo.md");
        (await File.ReadAllTextAsync(onDisk("lists/todo.md"))).ShouldBe("eggs\n");

        var edited = await JsonAsync(agent.CallAsync(AppCalls.Operations.Edit, app, new JsonObject
        {
            ["filePath"] = "/notes/lists/todo.md",
            ["edits"] = new JsonArray(new JsonObject { ["oldString"] = "eggs", ["newString"] = "eggs\nbread" })
        }, _her));
        edited["filePath"]!.GetValue<string>().ShouldBe("/notes/lists/todo.md");
        edited["totalOccurrencesReplaced"]!.GetValue<int>().ShouldBe(1);
        (await File.ReadAllTextAsync(onDisk("lists/todo.md"))).ShouldBe("eggs\nbread\n");

        var moved = await JsonAsync(agent.CallAsync(AppCalls.Operations.Move, app,
            new JsonObject { ["sourcePath"] = "/notes/lists/todo.md", ["destinationPath"] = "/notes/lists/done/todo.md" }, _her));
        moved["destination"]!.GetValue<string>().ShouldBe("/notes/lists/done/todo.md");
        File.Exists(onDisk("lists/todo.md")).ShouldBeFalse();
        (await File.ReadAllTextAsync(onDisk("lists/done/todo.md"))).ShouldBe("eggs\nbread\n");

        var removed = await JsonAsync(agent.CallAsync(AppCalls.Operations.Remove, app,
            new JsonObject { ["path"] = "/notes/lists/done/todo.md" }, _her));
        removed["originalPath"]!.GetValue<string>().ShouldBe("/notes/lists/done/todo.md");
        File.Exists(onDisk("lists/done/todo.md")).ShouldBeFalse();
        (await File.ReadAllTextAsync(onDisk("lists/shopping.md"))).ShouldBe("milk\n");
    }

    // A kitchen app arms a countdown as the file tool would: its timer.json created under /timers, listed
    // there, and ringing for the viewer on their own channels once due; removing a timer's directory cancels
    // it, as the remove tool does.
    [Fact]
    public async Task APageCreatesATimer_ThatListsAndRingsForTheViewer_AndARemoveCancelsIt()
    {
        var households = new AgentHouseholds();
        await using var timers = await TimersServer.StartAsync(households);
        households.Add(SugaryServer.Her.TenantId, Jonas(timers.Endpoint));
        await using var agent = await AppCallsAgent.StartAsync(households);
        var kitchen = _lightsApp with { Reads = ["/timers"], Writes = ["/timers"] };
        JsonObject timer(int seconds, string text) => new()
        {
            ["content"] = new JsonObject { ["durationSeconds"] = seconds, ["text"] = text }.ToJsonString()
        };

        var pasta = timer(2, "pasta is ready");
        pasta["filePath"] = "/timers/pasta/timer.json";
        var soup = timer(600, "soup is ready");
        soup["filePath"] = "/timers/soup/timer.json";
        var created = await JsonAsync(agent.CallAsync(AppCalls.Operations.Create, kitchen, pasta, _her));
        await JsonAsync(agent.CallAsync(AppCalls.Operations.Create, kitchen, soup, _her));
        var cancelled = await JsonAsync(agent.CallAsync(AppCalls.Operations.Remove, kitchen, new JsonObject { ["path"] = "/timers/soup" }, _her));
        var listed = await JsonAsync(agent.CallAsync(AppCalls.Operations.Glob, kitchen,
            new JsonObject { ["basePath"] = "/timers", ["pattern"] = "*/" }, _her));

        created["filePath"]!.GetValue<string>().ShouldBe("/timers/pasta/timer.json");
        cancelled["originalPath"]!.GetValue<string>().ShouldBe("/timers/soup");
        listed["entries"]!.AsArray().Select(e => e!.GetValue<string>()).ShouldBe(["/timers/pasta/"]);
        await timers.AdvanceUntilRungAsync();
        var rung = timers.Rung.ShouldHaveSingleItem();
        rung.People.ShouldHaveSingleItem().ShouldBe(new Account(SugaryServer.Her.TenantId, SugaryServer.Her.UserId));
        rung.Text.ShouldBe("pasta is ready");
    }

    // A kitchen app times the oven on the kitchen's satellite: the timer names its target as the timers mount
    // takes one, is checked against the viewer's household's own satellites as it is armed, and once due rings
    // there, on that household's voice server, never on the viewer's channels. A target no satellite answers to
    // is refused as the mount refuses it, naming the ones there are, and arms nothing.
    [Fact]
    public async Task APagesTimerOnASatellite_RingsThereOnTheViewersHouseholdsVoiceServer()
    {
        var households = new AgentHouseholds();
        await using var timers = await TimersServer.StartAsync(households);
        households.Add(SugaryServer.Her.TenantId, Jonas(timers.Endpoint));
        await using var agent = await AppCallsAgent.StartAsync(households);
        var kitchen = _lightsApp with { Reads = ["/timers"], Writes = ["/timers/*/timer.json"] };
        JsonObject timer(string id, string satellite) => new()
        {
            ["filePath"] = $"/timers/{id}/timer.json",
            ["content"] = new JsonObject
            {
                ["durationSeconds"] = 2, ["text"] = "the oven is ready", ["target"] = new JsonObject { ["satelliteId"] = satellite }
            }.ToJsonString()
        };

        await JsonAsync(agent.CallAsync(AppCalls.Operations.Create, kitchen, timer("oven", "kitchen-01"), _her));
        var refused = await RefusedAsync(agent.CallAsync(AppCalls.Operations.Create, kitchen, timer("hob", "garage-01"), _her),
            ToolError.Codes.NotFound, "garage-01");
        refused["hint"]!.GetValue<string>().ShouldContain("kitchen-01");
        var listed = await JsonAsync(agent.CallAsync(AppCalls.Operations.Glob, kitchen,
            new JsonObject { ["basePath"] = "/timers", ["pattern"] = "*/" }, _her));

        listed["entries"]!.AsArray().Select(e => e!.GetValue<string>()).ShouldBe(["/timers/oven/"]);
        await timers.AdvanceUntilRungAsync();
        var (household, ring) = timers.RungOnSatellites.ShouldHaveSingleItem();
        household.ShouldBe(SugaryServer.Her.TenantId);
        ring.Target.SatelliteId.ShouldBe("kitchen-01");
        ring.Text.ShouldBe("the oven is ready");
        timers.Rung.ShouldBeEmpty("a timer naming a satellite that took it rings nowhere else");
    }

    // A check's timer is never armed and its cancel cancels nothing: a create and a remove under the check's
    // token are answered mocked, an edit is refused as the timers mount refuses one (it edits nothing), and
    // only the viewer's own timer is listed and rings.
    [Fact]
    public async Task AChecksTimer_IsNeverArmed_AndItsCancelCancelsNothing()
    {
        var households = new AgentHouseholds();
        await using var timers = await TimersServer.StartAsync(households);
        households.Add(SugaryServer.Her.TenantId, Jonas(timers.Endpoint));
        await using var agent = await AppCallsAgent.StartAsync(households);
        var kitchen = _lightsApp with { Reads = ["/timers"], Writes = ["/timers"] };
        JsonObject timer(string id, string text) => new()
        {
            ["filePath"] = $"/timers/{id}/timer.json",
            ["content"] = new JsonObject { ["durationSeconds"] = 2, ["text"] = text }.ToJsonString()
        };

        await JsonAsync(WriteAsync(agent, AppCalls.Operations.Create, kitchen, timer("pasta", "pasta is ready"), byCheck: false));
        await MockedAsync(WriteAsync(agent, AppCalls.Operations.Create, kitchen, timer("soup", "soup is ready"), byCheck: true));
        await MockedAsync(WriteAsync(agent, AppCalls.Operations.Remove, kitchen, new JsonObject { ["path"] = "/timers/pasta" }, byCheck: true));
        await RefusedAsync(WriteAsync(agent, AppCalls.Operations.Edit, kitchen, new JsonObject
        {
            ["filePath"] = "/timers/pasta/timer.json",
            ["edits"] = new JsonArray(new JsonObject { ["oldString"] = "pasta", ["newString"] = "rice" })
        }, byCheck: true), ToolError.Codes.UnsupportedOperation, "text_edit");
        var listed = await JsonAsync(agent.CallAsync(AppCalls.Operations.Glob, kitchen,
            new JsonObject { ["basePath"] = "/timers", ["pattern"] = "*/" }, _her));

        listed["entries"]!.AsArray().Select(e => e!.GetValue<string>()).ShouldBe(["/timers/pasta/"]);
        await timers.AdvanceUntilRungAsync();
        timers.Rung.ShouldHaveSingleItem().Text.ShouldBe("pasta is ready");
    }

    // A move needs both its ends covered: a file moved out of what the app may write, or into it from
    // elsewhere, is refused with the permission envelope naming the end no pattern covers, and both ends
    // stay as they were.
    [Theory]
    [InlineData("/notes/lists/shopping.md", "/notes/archive/shopping.md", "/notes/archive/shopping.md")]
    [InlineData("/notes/private.md", "/notes/lists/private.md", "/notes/private.md")]
    public async Task AMoveWithAnEndNoPatternCovers_IsRefused_AndBothEndsStay(string source, string destination, string uncovered)
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string>
        {
            ["lists/shopping.md"] = "milk\n", ["private.md"] = "kept\n"
        });
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint));

        await RefusedAsync(agent.CallAsync(AppCalls.Operations.Move, _lightsApp with { Writes = ["/notes/lists/*"] },
            new JsonObject { ["sourcePath"] = source, ["destinationPath"] = destination }, _her), ToolError.Codes.PermissionDenied, uncovered);

        File.Exists(Path.Combine(notes.Directory, source[7..])).ShouldBeTrue();
        File.Exists(Path.Combine(notes.Directory, destination[7..])).ShouldBeFalse();
    }

    // A move's destination is gated as its source is: a mount the bridge never serves (a shell's own disk,
    // as the sandbox is) is not there for an app, though a pattern names it and the agent mounts it, and
    // nothing moves.
    [Fact]
    public async Task AMoveOntoAMountTheBridgeDoesNotServe_IsNotFound_AndNothingMoves()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "x" });
        await using var box = await TextFileServer.StartAsync("box", new Dictionary<string, string>(), shell: true);
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint, box.Endpoint));

        await RefusedAsync(agent.CallAsync(AppCalls.Operations.Move, _lightsApp with { Writes = ["/notes", "/box"] },
            new JsonObject { ["sourcePath"] = "/notes/a.md", ["destinationPath"] = "/box/a.md" }, _her), ToolError.Codes.NotFound, "/box/a.md");

        File.Exists(Path.Combine(notes.Directory, "a.md")).ShouldBeTrue();
        System.IO.Directory.GetFileSystemEntries(box.Directory).ShouldBeEmpty();
    }

    // What a file write takes is the tool's own arguments by the tool's own names, each of its type: anything
    // else is the app's own invalid argument, named as the tool names it, and a path that climbs or names a
    // mount point alone never reaches a pattern, since `**` would cover it. Every shape of path a run's
    // refuses (Malformed) is refused here by the same rule.
    private static readonly (string Operation, string Arguments, string Named)[] _malformedWrites =
    [
        (AppCalls.Operations.Create, """{"content":"x"}""", "filePath"),
        (AppCalls.Operations.Create, """{"filePath":"/notes/a.md"}""", "content"),
        (AppCalls.Operations.Create, """{"filePath":"/notes/a.md","content":{"durationSeconds":60}}""", "content"),
        (AppCalls.Operations.Create, """{"filePath":"/notes/a.md","content":"x","overwrite":"yes"}""", "overwrite"),
        (AppCalls.Operations.Create, """{"filePath":"/notes/a.md","content":"x","createDirectories":1}""", "createDirectories"),
        (AppCalls.Operations.Create, """{"filePath":"notes/a.md","content":"x"}""", "filePath 'notes/a.md'"),
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md"}""", "edits"),
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md","edits":"x"}""", "edits"),
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md","edits":["x"]}""", "edits"),
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md","edits":[{"newString":"y"}]}""", "oldString"),
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md","edits":[{"oldString":"x","newString":7}]}""", "newString"),
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md","edits":[{"oldString":"x","newString":"y","replaceAll":"all"}]}""", "replaceAll"),
        (AppCalls.Operations.Remove, """{}""", "path"),
        (AppCalls.Operations.Remove, """{"path":"/notes"}""", "path '/notes'"),
        (AppCalls.Operations.Move, """{"destinationPath":"/notes/b.md"}""", "sourcePath"),
        (AppCalls.Operations.Move, """{"sourcePath":"/notes/a.md"}""", "destinationPath"),
        (AppCalls.Operations.Move, """{"sourcePath":"/notes/a.md","destinationPath":"/notes/x/../../b.md"}""", "destinationPath"),
        (AppCalls.Operations.Move, """{"sourcePath":"/notes/a.md","destinationPath":"/notes/b.md","overwrite":"no"}""", "overwrite"),
    ];

    // One mount and one agent for every shape: a refusal writes nothing, which each shape is held to.
    [Fact]
    public async Task AFileWriteOfTheWrongShape_IsTheCallersInvalidArgument_NamedAsTheToolNamesIt()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "x" });
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint));

        foreach (var (operation, arguments, named) in _malformedWrites)
        {
            var refused = await RefusedAsync(agent.CallAsync(operation, _lightsApp with { Writes = ["/notes/**"] },
                JsonNode.Parse(arguments)!.AsObject(), _her), ToolError.Codes.InvalidArgument, named);

            refused["retryable"]!.GetValue<bool>().ShouldBeFalse(arguments);
            (await File.ReadAllTextAsync(Path.Combine(notes.Directory, "a.md"))).ShouldBe("x", arguments);
            System.IO.Directory.GetFileSystemEntries(notes.Directory).ShouldBe([Path.Combine(notes.Directory, "a.md")], arguments);
        }
    }

    // A file write is as unasked as the agent's own file tool would be: its whitelist decides, as the
    // approval client would, and an agent not offered the tool at all writes nothing with it — a check's
    // mocked write alike.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileWriteTheBuildingAgentWouldAskAbout_IsRefusedWithThePermissionEnvelope(bool byCheck)
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "x" });
        await using var agent = await AgentOverAsync(
            Jonas(notes.Endpoint) with { WhitelistPatterns = ["domain__filesystem__glob", "domain__filesystem__move"] },
            Jonas(notes.Endpoint) with { Id = "nabu", Name = "Nabu", EnabledFeatures = ["filesystem.glob", "filesystem.create"] });
        var app = _lightsApp with { Writes = ["/notes"] };
        var create = new JsonObject { ["filePath"] = "/notes/b.md", ["content"] = "y" };

        await RefusedAsync(WriteAsync(agent, AppCalls.Operations.Create, app, create, byCheck), ToolError.Codes.PermissionDenied, "text_create");
        await RefusedAsync(WriteAsync(agent, AppCalls.Operations.Remove, app with { Agent = "nabu" },
            new JsonObject { ["path"] = "/notes/a.md" }, byCheck), ToolError.Codes.PermissionDenied, "remove");

        File.Exists(Path.Combine(notes.Directory, "b.md")).ShouldBeFalse();
        File.Exists(Path.Combine(notes.Directory, "a.md")).ShouldBeTrue();
    }

    // A check's write is refused where the real one would be, with the envelope the real one gets: an edit
    // whose old text is not in the file as it is, or there twice, or no edit at all; a create over a file
    // there without overwrite; a remove or a move of nothing; a path no pattern covers. The same write on
    // the viewer's assertion is refused with the same code, and nothing changes either way.
    private static readonly (string Operation, string Arguments, string ErrorCode, string Named)[] _refusedAlike =
    [
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md","edits":[{"oldString":"bread","newString":"x"}]}""", ToolError.Codes.InvalidArgument, "bread"),
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md","edits":[{"oldString":"1: milk","newString":"x"}]}""", ToolError.Codes.InvalidArgument, "1: milk"),
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md","edits":[{"oldString":"milk","newString":"x"}]}""", ToolError.Codes.InvalidArgument, "2 occurrences"),
        (AppCalls.Operations.Edit, """{"filePath":"/notes/a.md","edits":[]}""", ToolError.Codes.InvalidArgument, "at least one"),
        (AppCalls.Operations.Create, """{"filePath":"/notes/a.md","content":"x"}""", ToolError.Codes.AlreadyExists, "/notes/a.md"),
        (AppCalls.Operations.Remove, """{"path":"/notes/none.md"}""", ToolError.Codes.NotFound, "/notes/none.md"),
        (AppCalls.Operations.Move, """{"sourcePath":"/notes/none.md","destinationPath":"/notes/b.md"}""", ToolError.Codes.NotFound, "/notes/none.md"),
        (AppCalls.Operations.Create, """{"filePath":"/notes/lists/b.md","content":"x"}""", ToolError.Codes.PermissionDenied, "/notes/lists/b.md"),
    ];

    [Fact]
    public async Task ACheckWriteTheRealOneWouldRefuse_IsRefusedWithItsEnvelope()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "milk\neggs\nmilk\n" });
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint));
        var app = _lightsApp with { Writes = ["/notes/*.md"] };

        foreach (var (operation, arguments, errorCode, named) in _refusedAlike)
        {
            await RefusedAsync(WriteAsync(agent, operation, app, JsonNode.Parse(arguments)!.AsObject(), byCheck: true), errorCode, named);
            await RefusedAsync(WriteAsync(agent, operation, app, JsonNode.Parse(arguments)!.AsObject(), byCheck: false), errorCode, "");

            System.IO.Directory.GetFileSystemEntries(notes.Directory).ShouldBe([Path.Combine(notes.Directory, "a.md")], arguments);
            (await File.ReadAllTextAsync(Path.Combine(notes.Directory, "a.md"))).ShouldBe("milk\neggs\nmilk\n", arguments);
        }
    }

    // A check's run of an action the entity does not have is answered as the real run is — the catalog's exit
    // 127, a stderr naming it missing — and said to be mocked; nothing reaches the home either way.
    [Fact]
    public async Task ACheckRunOfAMissingAction_AnswersExit127AsTheRealRunDoes_AndRunsNothing()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));

        var missing = await MockedAsync(WriteAsync(agent, AppCalls.Operations.Run, _lightsApp with { Writes = ["/ha"] },
            Run("/ha/lock.front/explode"), byCheck: true));
        await RefusedAsync(WriteAsync(agent, AppCalls.Operations.Run, _lightsApp, Run("/ha/lock.front/unlock"), byCheck: true),
            ToolError.Codes.PermissionDenied, "/ha/light.*/turn_*");

        missing["exitCode"]!.GetValue<int>().ShouldBe(127);
        missing["stdout"]!.GetValue<string>().ShouldBe("");
        missing["stderr"]!.GetValue<string>().ShouldContain("explode");
        ha.Ran.ShouldBeEmpty();
    }

    // A check's move across two mounts is judged as the real move across them is — the transfer's, never the
    // source mount's own move: onto a file the destination already holds it is refused as the real one is, and
    // onto a free name it is mocked; both mounts stay as they were.
    [Fact]
    public async Task ACheckMoveAcrossMounts_IsJudgedAsTheTransferIs()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "milk\n" });
        await using var docs = await TextFileServer.StartAsync("docs", new Dictionary<string, string> { ["a.md"] = "old\n" });
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint, docs.Endpoint));
        var app = _lightsApp with { Writes = ["/notes", "/docs"] };
        JsonObject move(string destination) => new() { ["sourcePath"] = "/notes/a.md", ["destinationPath"] = destination };

        var real = await RefusedAsync(WriteAsync(agent, AppCalls.Operations.Move, app, move("/docs/a.md"), byCheck: false), "", "");
        await RefusedAsync(WriteAsync(agent, AppCalls.Operations.Move, app, move("/docs/a.md"), byCheck: true),
            real["errorCode"]!.GetValue<string>(), "");
        var moved = await MockedAsync(WriteAsync(agent, AppCalls.Operations.Move, app, move("/docs/b.md"), byCheck: true));

        moved["source"]!.GetValue<string>().ShouldBe("/notes/a.md");
        moved["destination"]!.GetValue<string>().ShouldBe("/docs/b.md");
        (await File.ReadAllTextAsync(Path.Combine(notes.Directory, "a.md"))).ShouldBe("milk\n");
        System.IO.Directory.GetFileSystemEntries(docs.Directory).ShouldBe([Path.Combine(docs.Directory, "a.md")]);
        (await File.ReadAllTextAsync(Path.Combine(docs.Directory, "a.md"))).ShouldBe("old\n");
    }

    // A check's move across two mounts onto one that takes no bytes (publishes no fs_blob_write) is refused as the
    // real transfer refuses it, a file's move whole and a directory's entry by entry; neither mount changes.
    [Theory]
    [InlineData("/notes/a.md")]
    [InlineData("/notes/lists")]
    public async Task ACheckMoveOntoAMountTakingNoBytes_IsAnsweredAsTheRealTransferIs(string source)
    {
        await using var notes = await TextFileServer.StartAsync("notes",
            new Dictionary<string, string> { ["a.md"] = "milk\n", ["lists/b.md"] = "eggs\n" });
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint, ha.Endpoint));
        var app = _lightsApp with { Writes = ["/notes", "/ha"] };
        var move = new JsonObject { ["sourcePath"] = source, ["destinationPath"] = "/ha/b" };

        using var realSent = await WriteAsync(agent, AppCalls.Operations.Move, app, move.DeepClone().AsObject(), byCheck: false);
        using var mockedSent = await WriteAsync(agent, AppCalls.Operations.Move, app, move.DeepClone().AsObject(), byCheck: true);
        var real = await realSent.Content.ReadAsStringAsync();

        real.ShouldContain($"does not support '{FileSystemBackendBase.BlobWriteOperation}'");
        mockedSent.StatusCode.ShouldBe(realSent.StatusCode);
        (await mockedSent.Content.ReadAsStringAsync()).ShouldBe(real);
        (await File.ReadAllTextAsync(Path.Combine(notes.Directory, "a.md"))).ShouldBe("milk\n");
        (await File.ReadAllTextAsync(Path.Combine(notes.Directory, "lists", "b.md"))).ShouldBe("eggs\n");
    }

    // What a check's write is gated on is what the real write's own tool is gated on, no more: an agent
    // whitelisted for the edit and the remove alone, whose info and read would ask, has both mocked.
    [Fact]
    public async Task ACheckWrite_IsGatedOnItsOwnToolAlone()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "milk\n" });
        await using var agent = await AgentOverAsync(
            Jonas(notes.Endpoint) with { WhitelistPatterns = ["domain__filesystem__text_edit", "domain__filesystem__remove"] });
        var app = _lightsApp with { Writes = ["/notes"] };

        await MockedAsync(WriteAsync(agent, AppCalls.Operations.Edit, app, new JsonObject
        {
            ["filePath"] = "/notes/a.md", ["edits"] = new JsonArray(new JsonObject { ["oldString"] = "milk", ["newString"] = "eggs" })
        }, byCheck: true));
        await MockedAsync(WriteAsync(agent, AppCalls.Operations.Remove, app, new JsonObject { ["path"] = "/notes/a.md" }, byCheck: true));

        (await File.ReadAllTextAsync(Path.Combine(notes.Directory, "a.md"))).ShouldBe("milk\n");
    }

    // Whether a write is mocked is the agent's alone, from the credential it verified: nothing the apps server
    // forwards beside it — an argument or a header saying so — turns a check's write real or a viewer's mocked.
    [Fact]
    public async Task NothingForwarded_TurnsTheMockOnOrOff()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string>());
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint));
        var app = _lightsApp with { Writes = ["/notes"] };
        var saying = new Dictionary<string, string> { ["X-App-Check"] = "false", ["X-Mocked"] = "true" };
        JsonObject create(string name, bool mocked) =>
            new() { ["filePath"] = $"/notes/{name}", ["content"] = "x", ["mocked"] = mocked, ["check"] = !mocked };

        await MockedAsync(agent.CallAsync(AppCalls.Operations.Create, app, create("checked.md", mocked: false),
            assertion: null, headers: saying, callToken: TestCheckCalls.Of(SugaryServer.Her)));
        var real = await JsonAsync(agent.CallAsync(AppCalls.Operations.Create, app, create("viewed.md", mocked: true), _her, headers: saying));

        real["mocked"].ShouldBeNull();
        System.IO.Directory.GetFileSystemEntries(notes.Directory).ShouldBe([Path.Combine(notes.Directory, "viewed.md")]);
    }

    private static JsonObject Run(string path, params string[] args) =>
        new() { ["path"] = path, ["args"] = new JsonArray([.. args.Select(a => (JsonNode)a)]) };

    // A write as the apps server forwards it: on the viewer's assertion, or on a check's call token alone.
    private static Task<HttpResponseMessage> WriteAsync(AppCallsAgent agent, string operation, AppCallScope app, JsonObject arguments, bool byCheck) =>
        byCheck
            ? agent.CallAsync(operation, app, arguments, assertion: null, callToken: TestCheckCalls.Of(SugaryServer.Her))
            : agent.CallAsync(operation, app, arguments, _her);

    private static async Task<AppCallsAgent> AgentOverAsync(params AgentDefinition[] agents)
    {
        var households = new AgentHouseholds();
        households.Add(SugaryServer.Her.TenantId, agents);
        return await AppCallsAgent.StartAsync(households);
    }

    private static AgentDefinition Jonas(params string[] endpoints) => new()
    {
        Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = endpoints, EnabledFeatures = ["filesystem"],
        WhitelistPatterns = ["domain__filesystem__*"]
    };

    // The tools' envelope, answered 422, its message naming what it should.
    private static async Task<JsonNode> RefusedAsync(Task<HttpResponseMessage> sent, string errorCode, string named)
    {
        using var response = await sent;
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, body.ToJsonString());
        body["ok"]!.GetValue<bool>().ShouldBeFalse();
        if (errorCode.Length > 0)
        {
            body["errorCode"]!.GetValue<string>().ShouldBe(errorCode, body.ToJsonString());
        }

        body["message"]!.GetValue<string>().ShouldContain(named);
        return body;
    }

    // A write answered as made, and said to be a check's mock.
    private static async Task<JsonNode> MockedAsync(Task<HttpResponseMessage> sent)
    {
        var body = await JsonAsync(sent);
        (body["mocked"]?.GetValue<bool>()).ShouldBe(true, body.ToJsonString());
        return body;
    }

    private static async Task<JsonNode> JsonAsync(Task<HttpResponseMessage> sent)
    {
        using var response = await sent;
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        return body;
    }
}