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