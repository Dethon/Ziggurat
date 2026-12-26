using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.Tools;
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