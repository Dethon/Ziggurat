using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.Security;
using Domain.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A built app's page writes the household at /_vfs/<write> on its own origin, settled exactly as a read
// is: the viewer by the app session, the app by the Host, then forwarded to the agent's real route with
// the origin's own manifest's writes beside its reads — here a run, over a home in process.
public sealed class AppsWritesTests : IAsyncLifetime
{
    private const string Lights = """
                                  {"name":"Lights","accentColor":"#e9601f","description":"The kitchen's lights.",
                                   "reads":["/notes"],"writes":["/ha/light.*/turn_*","/notes/lists/**"]}
                                  """;

    private static readonly JsonObject _turnOn = Run("/ha/light.kitchen/turn_on");

    private HomeActionsServer _ha = null!;
    private TextFileServer _notes = null!;
    private AppCallsAgent _agent = null!;
    private AppsServer _apps = null!;
    private string _id = null!;

    public async Task InitializeAsync()
    {
        _ha = await HomeActionsServer.StartAsync();
        _notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["lists/shopping.md"] = "milk\n" });
        var households = new AgentHouseholds();
        households.Add(AppsServer.Her.TenantId, new AgentDefinition
        {
            Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [_ha.Endpoint, _notes.Endpoint], EnabledFeatures = ["filesystem"],
            WhitelistPatterns = ["domain__filesystem__*"]
        });
        _agent = await AppCallsAgent.StartAsync(households);
        _apps = await AppsServer.StartAsync(settings => settings with { AgentUrl = _agent.Address });
        _id = await PublishedLightsAsync(_apps);
    }

    private static async Task<string> PublishedLightsAsync(AppsServer apps)
    {
        var id = AppsServer.IdIn(await apps.AppAsync(AppsServer.Her, "lights"));
        await apps.CreateAsync(AppsServer.Her, "/lights/app.json", Lights, overwrite: true);
        await apps.CreateAsync(AppsServer.Her, "/lights/index.html", "<h1>Lights</h1>");
        await apps.ExecAsync(AppsServer.Her, "/lights", "./publish");
        return id;
    }

    public async Task DisposeAsync()
    {
        await _apps.DisposeAsync();
        await _agent.DisposeAsync();
        await _ha.DisposeAsync();
        await _notes.DisposeAsync();
    }

    // The author's own app, not shared, writes under its whole manifest: the action runs as her, on the
    // apps channel, and the page reads what it printed and how it ended.
    [Fact]
    public async Task ARunOnTheAppsOrigin_RunsAsTheViewer_AndAnswersWhatTheActionDid()
    {
        var host = _apps.Published("lights", _id);

        using var run = await _apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Her, host));

        var body = JsonNode.Parse(await run.Content.ReadAsStringAsync())!;
        run.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        body["exitCode"]!.GetValue<int>().ShouldBe(0);
        body["stdout"]!.GetValue<string>().ShouldBe("light.kitchen: turn_on\n");
        run.Headers.CacheControl!.NoStore.ShouldBeTrue();
        _ha.Ran.ShouldBe([$"{AppsServer.Her.UserId} on {AppChannels.Apps}: light.kitchen ./turn_on"]);
    }

    // A page's file writes go the same way as its runs, each forwarded by its operation and answered with the
    // file tool's own result, and the mount changes as the tool would change it, as the viewer.
    [Fact]
    public async Task ACreateEditMoveAndRemoveOnTheAppsOrigin_AreEachTheToolsCall_AnsweredAsTheToolAnswers()
    {
        var host = _apps.Published("lights", _id);
        var session = _apps.SessionFor(AppsServer.Her, host);
        string onDisk(string path) => Path.Combine(_notes.Directory, path);

        var created = await OkAsync(_apps.ReadAsync(host, AppCalls.Operations.Create,
            new JsonObject { ["filePath"] = "/notes/lists/todo.md", ["content"] = "eggs\n" }, session));
        var edited = await OkAsync(_apps.ReadAsync(host, AppCalls.Operations.Edit, new JsonObject
        {
            ["filePath"] = "/notes/lists/todo.md",
            ["edits"] = new JsonArray(new JsonObject { ["oldString"] = "eggs", ["newString"] = "bread" })
        }, session));
        var moved = await OkAsync(_apps.ReadAsync(host, AppCalls.Operations.Move,
            new JsonObject { ["sourcePath"] = "/notes/lists/todo.md", ["destinationPath"] = "/notes/lists/done.md" }, session));
        (await File.ReadAllTextAsync(onDisk("lists/done.md"))).ShouldBe("bread\n");
        var removed = await OkAsync(_apps.ReadAsync(host, AppCalls.Operations.Remove,
            new JsonObject { ["path"] = "/notes/lists/done.md" }, session));

        created["filePath"]!.GetValue<string>().ShouldBe("/notes/lists/todo.md");
        edited["totalOccurrencesReplaced"]!.GetValue<int>().ShouldBe(1);
        moved["destination"]!.GetValue<string>().ShouldBe("/notes/lists/done.md");
        removed["originalPath"]!.GetValue<string>().ShouldBe("/notes/lists/done.md");
        File.Exists(onDisk("lists/todo.md")).ShouldBeFalse();
        File.Exists(onDisk("lists/done.md")).ShouldBeFalse();
    }

    // The app writes what the origin's own manifest says: the published origin its served commit's, so a
    // manifest being rewritten in the tree widens nothing until it is published; the preview the tree's.
    [Fact]
    public async Task TheWritesForwarded_AreTheOriginsOwnManifests()
    {
        await _apps.CreateAsync(AppsServer.Her, "/lights/app.json", Lights.Replace("/ha/light.*/turn_*", "/ha/lock.*/unlock"),
            overwrite: true);
        var published = _apps.Published("lights", _id);
        var preview = _apps.Preview("lights", _id);
        var unlock = Run("/ha/lock.front/unlock");

        using var servedLight = await _apps.ReadAsync(published, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Her, published));
        using var servedLock = await _apps.ReadAsync(published, AppCalls.Operations.Run, unlock, _apps.SessionFor(AppsServer.Her, published));
        using var treeLight = await _apps.ReadAsync(preview, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Her, preview));
        using var treeLock = await _apps.ReadAsync(preview, AppCalls.Operations.Run, unlock, _apps.SessionFor(AppsServer.Her, preview));

        servedLight.StatusCode.ShouldBe(HttpStatusCode.OK);
        treeLock.StatusCode.ShouldBe(HttpStatusCode.OK);
        await RefusedAsync(servedLock, "/ha/lock.front/unlock");
        await RefusedAsync(treeLight, "/ha/light.kitchen/turn_on");
        _ha.Ran.Count.ShouldBe(2);
    }

    // While the household shares an app, its published origin writes only the served manifest's patterns an
    // owner approved, each covered only by the same pattern as written, for every viewer, its author too: a
    // write beyond is refused naming an owner's approval, one within runs; its preview, its author's alone,
    // writes under the tree's manifest. Approving the pattern itself grants it.
    [Fact]
    public async Task ASharedApp_WritesOnlyWhatAnOwnerApproved_OnItsPublishedOrigin_ForEveryViewer()
    {
        var host = _apps.Published("lights", _id);
        var preview = _apps.Preview("lights", _id);
        var list = new JsonObject { ["filePath"] = "/notes/lists/todo.md", ["content"] = "eggs\n" };
        _apps.Spaces.Share(AppsServer.Her.TenantId, _id,
            approved: new AppReach { Writes = ["/ha/light.kitchen/turn_on", "/notes/lists/**"] });

        using var his = await _apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Him, host));
        using var hers = await _apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Her, host));
        using var tree = await _apps.ReadAsync(preview, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Her, preview));
        var listed = await OkAsync(_apps.ReadAsync(host, AppCalls.Operations.Create, list, _apps.SessionFor(AppsServer.Him, host)));
        _apps.Spaces.Share(AppsServer.Her.TenantId, _id,
            approved: new AppReach { Writes = ["/ha/light.*/turn_*", "/notes/lists/**"] });
        var approved = await OkAsync(_apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Him, host)));

        var refusal = await RefusedAsync(his, "/ha/light.kitchen/turn_on");
        refusal["message"]!.GetValue<string>().ShouldContain("granted /notes/lists/**");
        refusal["hint"]!.GetValue<string>().ShouldContain("owner approved");
        await RefusedAsync(hers, "/ha/light.kitchen/turn_on");
        tree.StatusCode.ShouldBe(HttpStatusCode.OK);
        listed["filePath"]!.GetValue<string>().ShouldBe("/notes/lists/todo.md");
        approved["exitCode"]!.GetValue<int>().ShouldBe(0);
        _ha.Ran.Count.ShouldBe(2);
    }

    // An approval naming no writes — every space shared before approvals named them — and none at all grant
    // none: the shared published origin writes nothing, for every viewer, its author too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASharedAppWhoseApprovalNamesNoWrites_WritesNothingOnItsPublishedOrigin(bool approvesReads)
    {
        var host = _apps.Published("lights", _id);
        _apps.Spaces.Share(AppsServer.Her.TenantId, _id, approved: approvesReads ? new AppReach { Reads = ["/ha"] } : null);

        using var his = await _apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Him, host));
        using var hers = await _apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Her, host));

        await RefusedAsync(his, "no writes");
        await RefusedAsync(hers, "no writes");
        _ha.Ran.ShouldBeEmpty();
    }

    // Writes need an owner's approval while an app is shared, so an approval that cannot be read grants none: the
    // author's published origin, opened all the same, reads under its whole manifest and writes nothing — told
    // to try again while the spaces are down, refused while they are refused — and nothing is forwarded. Her
    // preview, which never asks the spaces, writes for real.
    [Theory]
    [InlineData(false, HttpStatusCode.ServiceUnavailable, ToolError.Codes.TransientDependency)]
    [InlineData(true, HttpStatusCode.UnprocessableEntity, ToolError.Codes.PermissionDenied)]
    public async Task AnApprovalThatCannotBeRead_GrantsTheAuthorsPublishedOriginNoWrites(
        bool refused, HttpStatusCode status, string errorCode)
    {
        var host = _apps.Published("lights", _id);
        var preview = _apps.Preview("lights", _id);
        _apps.Spaces.Share(AppsServer.Her.TenantId, _id, approved: new AppReach { Writes = ["/ha/light.*/turn_*"] });
        _apps.Spaces.Down = !refused;
        _apps.Spaces.Refuses = refused;

        using var run = await _apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Her, host));
        using var create = await _apps.ReadAsync(host, AppCalls.Operations.Create,
            new JsonObject { ["filePath"] = "/notes/lists/todo.md", ["content"] = "eggs\n" }, _apps.SessionFor(AppsServer.Her, host));
        var read = await OkAsync(_apps.ReadAsync(host, AppCalls.Operations.Read,
            new JsonObject { ["filePath"] = "/notes/lists/shopping.md" }, _apps.SessionFor(AppsServer.Her, host)));
        var tree = await OkAsync(_apps.ReadAsync(preview, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Her, preview)));

        foreach (var withheld in new[] { run, create })
        {
            var envelope = JsonNode.Parse(await withheld.Content.ReadAsStringAsync())!;
            withheld.StatusCode.ShouldBe(status, envelope.ToJsonString());
            withheld.Headers.CacheControl!.NoStore.ShouldBeTrue();
            envelope["errorCode"]!.GetValue<string>().ShouldBe(errorCode);
            envelope["message"]!.GetValue<string>().ShouldContain("approved");
        }

        read["content"]!.GetValue<string>().ShouldContain("milk");
        tree["exitCode"]!.GetValue<int>().ShouldBe(0);
        File.Exists(Path.Combine(_notes.Directory, "lists/todo.md")).ShouldBeFalse();
        _ha.Ran.Count.ShouldBe(1);
    }

    // Nobody signed in, a signed-in person who may not open the app, and another origin's page are each
    // answered the one 404 a page gets, byte for byte: nothing is forwarded, and nothing runs.
    [Fact]
    public async Task ARunByNobodyByAStrangerOrFromAnotherOrigin_IsTheOne404()
    {
        var host = _apps.Published("lights", _id);
        var page = await _apps.GetAsync(host, "/missing.css", _apps.SessionFor(AppsServer.Him, host));

        using var signedOut = await _apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, session: null);
        using var stranger = await _apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Him, host));
        using var foreign = await _apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, _apps.SessionFor(AppsServer.Her, host),
            origin: $"https://other-abc123.{AppsServer.AppsDomain}");

        foreach (var answer in new[] { signedOut, stranger, foreign })
        {
            answer.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await answer.Content.ReadAsStringAsync()).ShouldBe(await page.Content.ReadAsStringAsync());
        }

        _ha.Ran.ShouldBeEmpty();
    }

    // One broken loop cannot flood the household: a session past its writes a minute is answered 429
    // `rate_limited` (retryable: its minute frees it), naming the limit, and nothing is forwarded until its minute is out. Reads are not
    // counted, and another session has a minute of its own.
    [Fact]
    public async Task ASessionPastItsWritesAMinute_IsAnswered429_AndNothingIsForwarded()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var apps = await AppsServer.StartAsync(
            s => s with { AgentUrl = _agent.Address, Writes = s.Writes with { PerSessionPerMinute = 2 } },
            services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        var host = apps.Published("lights", await PublishedLightsAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);
        var read = new JsonObject { ["filePath"] = "/notes/lists/shopping.md" };

        var answers = new List<HttpStatusCode>();
        foreach (var operation in new[] { AppCalls.Operations.Run, AppCalls.Operations.Read, AppCalls.Operations.Run, AppCalls.Operations.Read })
        {
            using var answer = await apps.ReadAsync(host, operation, operation == AppCalls.Operations.Run ? _turnOn : read, session);
            answers.Add(answer.StatusCode);
        }

        using var past = await apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, session);
        using var pastCreate = await apps.ReadAsync(host, AppCalls.Operations.Create,
            new JsonObject { ["filePath"] = "/notes/lists/loop.md", ["content"] = "loop\n" }, session);
        using var stillRead = await apps.ReadAsync(host, AppCalls.Operations.Read, read, session);
        using var another = await apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, apps.SessionFor(AppsServer.Her, host));
        clock.Advance(TimeSpan.FromMinutes(1));
        using var nextMinute = await apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, session);

        answers.ShouldAllBe(status => status == HttpStatusCode.OK);
        foreach (var refused in new[] { past, pastCreate })
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
            refused.Headers.CacheControl!.NoStore.ShouldBeTrue();
            var envelope = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!;
            envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.RateLimited);
            envelope["retryable"]!.GetValue<bool>().ShouldBeTrue();
            envelope["message"]!.GetValue<string>().ShouldContain("2 writes a minute");
        }

        stillRead.StatusCode.ShouldBe(HttpStatusCode.OK);
        another.StatusCode.ShouldBe(HttpStatusCode.OK);
        nextMinute.StatusCode.ShouldBe(HttpStatusCode.OK);
        File.Exists(Path.Combine(_notes.Directory, "lists/loop.md")).ShouldBeFalse();
        _ha.Ran.Count.ShouldBe(4);
    }

    // A check's session counts the same, so a check shows the agent an app that writes too often: past
    // the limit its write is the same 429, before the agent is asked anything.
    [Fact]
    public async Task AChecksSession_CountsItsWritesToo()
    {
        await using var apps = await AppsServer.StartAsync(
            s => s with { AgentUrl = _agent.Address, Writes = s.Writes with { PerSessionPerMinute = 1 } });
        var host = apps.Preview("lights", await PublishedLightsAsync(apps));
        var check = apps.CheckSessionFor(AppsServer.Her, host, "call-token", apps.Clock.GetUtcNow().AddSeconds(30));

        using var first = await apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, check);
        using var second = await apps.ReadAsync(host, AppCalls.Operations.Run, _turnOn, check);

        first.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        second.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        JsonNode.Parse(await second.Content.ReadAsStringAsync())!["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.RateLimited);
        _ha.Ran.ShouldBeEmpty();
    }

    private static async Task<JsonNode> OkAsync(Task<HttpResponseMessage> sent)
    {
        using var response = await sent;
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        return body;
    }

    private static JsonObject Run(string path) => new() { ["path"] = path, ["args"] = new JsonArray() };

    private static async Task<JsonNode> RefusedAsync(HttpResponseMessage response, string named)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied);
        envelope["message"]!.GetValue<string>().ShouldContain(named);
        return envelope;
    }
}