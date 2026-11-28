using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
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
    private static readonly AppReadScope _lightsApp = new() { Id = "abc123", Agent = "jonas", Writes = ["/ha/light.*/turn_*"] };

    private static readonly string _her = TestAssertions.Of(SugaryServer.Her, AppChannels.Apps);

    // The action runs on the mount as the viewer, its words each one word however they are spelled, and
    // the answer is the bridge's own: what the action printed and how it ended.
    [Fact]
    public async Task ARunOfACoveredAction_RunsAsTheViewer_AndAnswersTheActionsResult()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));

        var answer = await JsonAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp, Run("/ha/light.kitchen/turn_on",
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

        (await JsonAsync(agent.ReadAsync(AppReads.Operations.Run, app, Run("/ha/lock.front/unlock"), _her)))
            ["exitCode"]!.GetValue<int>().ShouldBe(0);
        (await JsonAsync(agent.ReadAsync(AppReads.Operations.Run, app, Run("/ha/turn_off"), _her)))
            ["exitCode"]!.GetValue<int>().ShouldBe(0);
        var unknown = await JsonAsync(agent.ReadAsync(AppReads.Operations.Run, app, Run("/ha/lock.front/explode"), _her));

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

        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp, Run(path), _her),
            ToolError.Codes.PermissionDenied, "/ha/light.*/turn_*");
        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp with { Writes = [] }, Run("/ha/light.kitchen/turn_on"), _her),
            ToolError.Codes.PermissionDenied, "no writes");
        ha.Ran.ShouldBeEmpty();
    }

    // A run is as unasked as the agent's own exec would be: its whitelist decides, as the approval client
    // would, and an agent not offered exec at all runs nothing.
    [Fact]
    public async Task ARunTheBuildingAgentWouldAskAbout_IsRefusedWithThePermissionEnvelope()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(
            Jonas(ha.Endpoint) with { WhitelistPatterns = ["domain__filesystem__glob"] },
            Jonas(ha.Endpoint) with { Id = "nabu", Name = "Nabu", EnabledFeatures = ["filesystem.glob"] });
        var run = Run("/ha/light.kitchen/turn_on");

        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp, run, _her), ToolError.Codes.PermissionDenied, "exec");
        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp with { Agent = "nabu" }, run, _her),
            ToolError.Codes.PermissionDenied, "exec");
        ha.Ran.ShouldBeEmpty();
    }

    // What a run takes is the action's path and its words, each a string: anything else is the app's own
    // invalid argument, and a path that climbs, doubles a slash or names no action by itself never reaches a
    // pattern, since `**` would cover it.
    public static TheoryData<string, string> Malformed => new()
    {
        { """{}""", "path" },
        { """{"path":7}""", "path" },
        { """{"path":"/ha/light.kitchen/turn_on","args":"brightness=50"}""", "args" },
        { """{"path":"/ha/light.kitchen/turn_on","args":[50]}""", "args" },
        { """{"path":"/ha/light.kitchen/turn_on","args":[null]}""", "args" },
        { """{"path":"ha/light.kitchen/turn_on"}""", "ha/light.kitchen/turn_on" },
        { """{"path":"/ha/light.kitchen/../lock.front/unlock"}""", ".." },
        { """{"path":"/ha/./light.kitchen/turn_on"}""", "/ha/./light.kitchen/turn_on" },
        { """{"path":"/ha//light.kitchen/turn_on"}""", "/ha//light.kitchen/turn_on" },
        { """{"path":"/ha"}""", "/ha" },
        { """{"path":"/ha/light.kitchen/turn_on now"}""", "turn_on now" },
        { """{"path":"/ha/light.kitchen/"}""", "/ha/light.kitchen/" }
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task ARunOfTheWrongShape_IsTheCallersInvalidArgument(string arguments, string named)
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));

        var refused = await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp with { Writes = ["/ha/**"] },
            JsonNode.Parse(arguments)!.AsObject(), _her), ToolError.Codes.InvalidArgument, named);

        refused["retryable"]!.GetValue<bool>().ShouldBeFalse();
        ha.Ran.ShouldBeEmpty();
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
        await using var agent = await AppReadsAgent.StartAsync(households, online: online);

        var refused = await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp, Run("/ha/light.kitchen/turn_on"), _her),
            ToolError.Codes.TransientDependency, "kit-home");
        refused["retryable"]!.GetValue<bool>().ShouldBeTrue();

        online["kit-home"] = ha.Endpoint;
        (await JsonAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp, Run("/ha/light.kitchen/turn_on"), _her)))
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
        await using var agent = await AppReadsAgent.StartAsync(households);
        var run = Run("/ha/light.kitchen/turn_on");

        households.Change(SugaryServer.Her.TenantId, h => h with { Suspended = true });
        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp, run, _her), ToolError.Codes.PermissionDenied, "suspended");

        households.Change(SugaryServer.Her.TenantId, h => h with { Suspended = false, DisabledPeople = [SugaryServer.Her.UserId] });
        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp, run, _her), ToolError.Codes.PermissionDenied, "disabled");

        households.Unreadable = true;
        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp, run, _her),
            ToolError.Codes.TransientDependency, "could not be read");
        ha.Ran.ShouldBeEmpty();
    }

    // A check presses every button its page has, once a viewport: until its writes are no-ops, a check
    // writes nothing at all, refused once its grant and words are judged.
    [Fact]
    public async Task ACheck_WritesNothing()
    {
        await using var ha = await HomeActionsServer.StartAsync();
        await using var agent = await AgentOverAsync(Jonas(ha.Endpoint));

        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Run, _lightsApp, Run("/ha/light.kitchen/turn_on"),
            assertion: null, callToken: TestCheckCalls.Of(SugaryServer.Her)), ToolError.Codes.PermissionDenied, "check");
        ha.Ran.ShouldBeEmpty();
    }

    // A check's file writes are refused alike, once their grant and words are judged, and the mount is as it
    // was.
    [Fact]
    public async Task ACheck_CreatesEditsRemovesAndMovesNothing()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "x" });
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint));
        var app = _lightsApp with { Writes = ["/notes"] };
        var check = TestCheckCalls.Of(SugaryServer.Her);

        foreach (var (operation, arguments) in new (string, JsonObject)[]
                 {
                     (AppReads.Operations.Create, new JsonObject { ["filePath"] = "/notes/b.md", ["content"] = "y" }),
                     (AppReads.Operations.Edit, new JsonObject
                     {
                         ["filePath"] = "/notes/a.md", ["edits"] = new JsonArray(new JsonObject { ["oldString"] = "x", ["newString"] = "z" })
                     }),
                     (AppReads.Operations.Remove, new JsonObject { ["path"] = "/notes/a.md" }),
                     (AppReads.Operations.Move, new JsonObject { ["sourcePath"] = "/notes/a.md", ["destinationPath"] = "/notes/c.md" })
                 })
        {
            await RefusedAsync(agent.ReadAsync(operation, app, arguments, assertion: null, callToken: check),
                ToolError.Codes.PermissionDenied, "check");
        }

        System.IO.Directory.GetFileSystemEntries(notes.Directory).ShouldBe([Path.Combine(notes.Directory, "a.md")]);
        (await File.ReadAllTextAsync(Path.Combine(notes.Directory, "a.md"))).ShouldBe("x");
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
        string OnDisk(string path) => Path.Combine(notes.Directory, path);

        var created = await JsonAsync(agent.ReadAsync(AppReads.Operations.Create, app,
            new JsonObject { ["filePath"] = "/notes/lists/todo.md", ["content"] = "eggs\n" }, _her));
        created["filePath"]!.GetValue<string>().ShouldBe("/notes/lists/todo.md");
        (await File.ReadAllTextAsync(OnDisk("lists/todo.md"))).ShouldBe("eggs\n");

        var edited = await JsonAsync(agent.ReadAsync(AppReads.Operations.Edit, app, new JsonObject
        {
            ["filePath"] = "/notes/lists/todo.md",
            ["edits"] = new JsonArray(new JsonObject { ["oldString"] = "eggs", ["newString"] = "eggs\nbread" })
        }, _her));
        edited["filePath"]!.GetValue<string>().ShouldBe("/notes/lists/todo.md");
        edited["totalOccurrencesReplaced"]!.GetValue<int>().ShouldBe(1);
        (await File.ReadAllTextAsync(OnDisk("lists/todo.md"))).ShouldBe("eggs\nbread\n");

        var moved = await JsonAsync(agent.ReadAsync(AppReads.Operations.Move, app,
            new JsonObject { ["sourcePath"] = "/notes/lists/todo.md", ["destinationPath"] = "/notes/lists/done/todo.md" }, _her));
        moved["destination"]!.GetValue<string>().ShouldBe("/notes/lists/done/todo.md");
        File.Exists(OnDisk("lists/todo.md")).ShouldBeFalse();
        (await File.ReadAllTextAsync(OnDisk("lists/done/todo.md"))).ShouldBe("eggs\nbread\n");

        var removed = await JsonAsync(agent.ReadAsync(AppReads.Operations.Remove, app,
            new JsonObject { ["path"] = "/notes/lists/done/todo.md" }, _her));
        removed["originalPath"]!.GetValue<string>().ShouldBe("/notes/lists/done/todo.md");
        File.Exists(OnDisk("lists/done/todo.md")).ShouldBeFalse();
        (await File.ReadAllTextAsync(OnDisk("lists/shopping.md"))).ShouldBe("milk\n");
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
        await using var agent = await AppReadsAgent.StartAsync(households);
        var kitchen = _lightsApp with { Reads = ["/timers"], Writes = ["/timers"] };
        JsonObject Timer(int seconds, string text) => new()
        {
            ["content"] = new JsonObject { ["durationSeconds"] = seconds, ["text"] = text }.ToJsonString()
        };

        var pasta = Timer(2, "pasta is ready");
        pasta["filePath"] = "/timers/pasta/timer.json";
        var soup = Timer(600, "soup is ready");
        soup["filePath"] = "/timers/soup/timer.json";
        var created = await JsonAsync(agent.ReadAsync(AppReads.Operations.Create, kitchen, pasta, _her));
        await JsonAsync(agent.ReadAsync(AppReads.Operations.Create, kitchen, soup, _her));
        var cancelled = await JsonAsync(agent.ReadAsync(AppReads.Operations.Remove, kitchen, new JsonObject { ["path"] = "/timers/soup" }, _her));
        var listed = await JsonAsync(agent.ReadAsync(AppReads.Operations.Glob, kitchen,
            new JsonObject { ["basePath"] = "/timers", ["pattern"] = "*/" }, _her));

        created["filePath"]!.GetValue<string>().ShouldBe("/timers/pasta/timer.json");
        cancelled["originalPath"]!.GetValue<string>().ShouldBe("/timers/soup");
        listed["entries"]!.AsArray().Select(e => e!.GetValue<string>()).ShouldBe(["/timers/pasta/"]);
        await timers.AdvanceUntilRungAsync();
        var rung = timers.Rung.ShouldHaveSingleItem();
        rung.Owner.ShouldBe(new Account(SugaryServer.Her.TenantId, SugaryServer.Her.UserId));
        rung.Text.ShouldBe("pasta is ready");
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

        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Move, _lightsApp with { Writes = ["/notes/lists/*"] },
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

        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Move, _lightsApp with { Writes = ["/notes", "/box"] },
            new JsonObject { ["sourcePath"] = "/notes/a.md", ["destinationPath"] = "/box/a.md" }, _her), ToolError.Codes.NotFound, "/box/a.md");

        File.Exists(Path.Combine(notes.Directory, "a.md")).ShouldBeTrue();
        System.IO.Directory.GetFileSystemEntries(box.Directory).ShouldBeEmpty();
    }

    // What a file write takes is the tool's own arguments by the tool's own names, each of its type: anything
    // else is the app's own invalid argument, named as the tool names it, and a path that climbs, doubles a
    // slash or names a mount point alone never reaches a pattern, since `**` would cover it.
    public static TheoryData<string, string, string> MalformedWrites => new()
    {
        { AppReads.Operations.Create, """{"content":"x"}""", "filePath" },
        { AppReads.Operations.Create, """{"filePath":"/notes/a.md"}""", "content" },
        { AppReads.Operations.Create, """{"filePath":"/notes/a.md","content":{"durationSeconds":60}}""", "content" },
        { AppReads.Operations.Create, """{"filePath":"/notes/a.md","content":"x","overwrite":"yes"}""", "overwrite" },
        { AppReads.Operations.Create, """{"filePath":"/notes/a.md","content":"x","createDirectories":1}""", "createDirectories" },
        { AppReads.Operations.Create, """{"filePath":"notes/a.md","content":"x"}""", "filePath 'notes/a.md'" },
        { AppReads.Operations.Create, """{"filePath":"/notes/lists/../a.md","content":"x"}""", ".." },
        { AppReads.Operations.Create, """{"filePath":"/notes/./a.md","content":"x"}""", "/notes/./a.md" },
        { AppReads.Operations.Create, """{"filePath":"/notes//a.md","content":"x"}""", "/notes//a.md" },
        { AppReads.Operations.Edit, """{"filePath":"/notes/a.md"}""", "edits" },
        { AppReads.Operations.Edit, """{"filePath":"/notes/a.md","edits":"x"}""", "edits" },
        { AppReads.Operations.Edit, """{"filePath":"/notes/a.md","edits":["x"]}""", "edits" },
        { AppReads.Operations.Edit, """{"filePath":"/notes/a.md","edits":[{"newString":"y"}]}""", "oldString" },
        { AppReads.Operations.Edit, """{"filePath":"/notes/a.md","edits":[{"oldString":"x","newString":7}]}""", "newString" },
        { AppReads.Operations.Edit, """{"filePath":"/notes/a.md","edits":[{"oldString":"x","newString":"y","replaceAll":"all"}]}""", "replaceAll" },
        { AppReads.Operations.Remove, """{}""", "path" },
        { AppReads.Operations.Remove, """{"path":"/notes"}""", "path '/notes'" },
        { AppReads.Operations.Remove, """{"path":"/notes/"}""", "path '/notes/'" },
        { AppReads.Operations.Move, """{"destinationPath":"/notes/b.md"}""", "sourcePath" },
        { AppReads.Operations.Move, """{"sourcePath":"/notes/a.md"}""", "destinationPath" },
        { AppReads.Operations.Move, """{"sourcePath":"/notes/a.md","destinationPath":"/notes/x/../../b.md"}""", "destinationPath" },
        { AppReads.Operations.Move, """{"sourcePath":"/notes/a.md","destinationPath":"/notes/b.md","overwrite":"no"}""", "overwrite" }
    };

    [Theory]
    [MemberData(nameof(MalformedWrites))]
    public async Task AFileWriteOfTheWrongShape_IsTheCallersInvalidArgument_NamedAsTheToolNamesIt(
        string operation, string arguments, string named)
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "x" });
        await using var agent = await AgentOverAsync(Jonas(notes.Endpoint));

        var refused = await RefusedAsync(agent.ReadAsync(operation, _lightsApp with { Writes = ["/notes/**"] },
            JsonNode.Parse(arguments)!.AsObject(), _her), ToolError.Codes.InvalidArgument, named);

        refused["retryable"]!.GetValue<bool>().ShouldBeFalse();
        (await File.ReadAllTextAsync(Path.Combine(notes.Directory, "a.md"))).ShouldBe("x");
        System.IO.Directory.GetFileSystemEntries(notes.Directory).ShouldBe([Path.Combine(notes.Directory, "a.md")]);
    }

    // A file write is as unasked as the agent's own file tool would be: its whitelist decides, as the
    // approval client would, and an agent not offered the tool at all writes nothing with it.
    [Fact]
    public async Task AFileWriteTheBuildingAgentWouldAskAbout_IsRefusedWithThePermissionEnvelope()
    {
        await using var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["a.md"] = "x" });
        await using var agent = await AgentOverAsync(
            Jonas(notes.Endpoint) with { WhitelistPatterns = ["domain__filesystem__glob", "domain__filesystem__move"] },
            Jonas(notes.Endpoint) with { Id = "nabu", Name = "Nabu", EnabledFeatures = ["filesystem.glob", "filesystem.create"] });
        var app = _lightsApp with { Writes = ["/notes"] };
        var create = new JsonObject { ["filePath"] = "/notes/b.md", ["content"] = "y" };

        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Create, app, create, _her), ToolError.Codes.PermissionDenied, "text_create");
        await RefusedAsync(agent.ReadAsync(AppReads.Operations.Remove, app with { Agent = "nabu" },
            new JsonObject { ["path"] = "/notes/a.md" }, _her), ToolError.Codes.PermissionDenied, "remove");

        File.Exists(Path.Combine(notes.Directory, "b.md")).ShouldBeFalse();
        File.Exists(Path.Combine(notes.Directory, "a.md")).ShouldBeTrue();
    }

    private static JsonObject Run(string path, params string[] args) =>
        new() { ["path"] = path, ["args"] = new JsonArray([.. args.Select(a => (JsonNode)a)]) };

    private static async Task<AppReadsAgent> AgentOverAsync(params AgentDefinition[] agents)
    {
        var households = new AgentHouseholds();
        households.Add(SugaryServer.Her.TenantId, agents);
        return await AppReadsAgent.StartAsync(households);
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
        body["errorCode"]!.GetValue<string>().ShouldBe(errorCode, body.ToJsonString());
        body["message"]!.GetValue<string>().ShouldContain(named);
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