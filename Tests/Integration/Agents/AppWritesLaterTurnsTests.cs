using System.Net;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
using Domain.Tools;
using Domain.Tools.HomeAssistant.Vfs;
using McpServerScheduling.Services;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

// What a built app's page writes may leave a later turn (user's decision, 2026-11-28): a schedule or a home
// watch it creates through the building agent, against the real scheduling and Home Assistant servers, is
// signed a delegation as its viewer, and fires as them. A page's write answers on no channel, so a fire it
// left naming no delivery goes where every unprompted fire's default goes, never to the apps channel.
public sealed class AppWritesLaterTurnsTests(McpSchedulingServerFixture scheduling) : IClassFixture<McpSchedulingServerFixture>
{
    private static readonly Account _viewer = new(SugaryServer.Her.TenantId, SugaryServer.Her.UserId);

    private static readonly string _her = TestAssertions.Of(SugaryServer.Her, AppChannels.Apps);

    private static readonly IReadOnlyList<ReplyTarget> _defaultDelivery = [new(ChannelIds.SignalR, null)];

    // A chores app sets up the viewer's weekly reminder as the schedules mount takes one: created at the
    // schedule's own directory, under the pattern the apps skill teaches.
    [Fact]
    public async Task APagesSchedule_FiresAsItsViewer_DeliveredWhereTheDefaultSays()
    {
        var id = $"water-{Guid.NewGuid():N}"[..14];
        await using var agent = await AgentOverAsync(scheduling.McpEndpoint);
        var chores = new AppCallScope { Id = "abc123", Agent = "jonas", Writes = ["/schedules/jonas/**"] };

        await OkAsync(agent.CallAsync(AppCalls.Operations.Create, chores, new JsonObject
        {
            ["filePath"] = $"/schedules/jonas/{id}",
            ["content"] = """{"prompt":"Remind me to water the plants","cron":"0 8 * * 1"}"""
        }, _her));

        var stored = (await scheduling.Services.GetRequiredService<IScheduleStore>().GetAsync(_viewer.TenantId, id, CancellationToken.None))
            .ShouldNotBeNull();
        stored.Delegation.ShouldNotBeNull();
        var fire = ScheduleFirePlanner.Plan(stored, TestDelegations.Delivery.DefaultDeliverTo, null, DateTimeOffset.UtcNow).Payload;
        fire.ReplyTo.ShouldBe(_defaultDelivery);
        (await TestDelegations.AdmitAsync(fire, "scheduling")).ShouldBeOfType<FireAdmission.Delegated>()
            .Identity.Account.ShouldBe(_viewer);
    }

    // A check presses the chores app's buttons too: its schedule is judged as a create (the schedule's own
    // directory free) and answered mocked, and nothing is stored, so nothing is signed or ever fires; its edit
    // of a schedule there is laid over the file as the mount renders it, mocked where it fits and refused as
    // the edit tool refuses where it does not, and the schedule stays as it was.
    [Fact]
    public async Task AChecksSchedule_IsNeverStored_AndItsEditChangesNothing()
    {
        var id = $"water-{Guid.NewGuid():N}"[..14];
        var kept = $"feed-{Guid.NewGuid():N}"[..13];
        await using var agent = await AgentOverAsync(scheduling.McpEndpoint);
        var chores = new AppCallScope { Id = "abc123", Agent = "jonas", Writes = ["/schedules/jonas/**"] };
        var check = TestCheckCalls.Of(SugaryServer.Her);
        JsonObject Schedule(string name) => new()
        {
            ["filePath"] = $"/schedules/jonas/{name}",
            ["content"] = """{"prompt":"Remind me to water the plants","cron":"0 8 * * 1"}"""
        };
        JsonObject Edit(string oldString) => new()
        {
            ["filePath"] = $"/schedules/jonas/{kept}/schedule.json",
            ["edits"] = new JsonArray(new JsonObject { ["oldString"] = oldString, ["newString"] = "0 9 * * 1" })
        };
        var store = scheduling.Services.GetRequiredService<IScheduleStore>();

        var created = await OkAsync(agent.CallAsync(AppCalls.Operations.Create, chores, Schedule(id), assertion: null, callToken: check));
        await OkAsync(agent.CallAsync(AppCalls.Operations.Create, chores, Schedule(kept), _her));
        var edited = await OkAsync(agent.CallAsync(AppCalls.Operations.Edit, chores, Edit("0 8 * * 1"), assertion: null, callToken: check));
        using var unmatched = await agent.CallAsync(AppCalls.Operations.Edit, chores, Edit("0 7 * * 1"), assertion: null, callToken: check);

        created["mocked"]!.GetValue<bool>().ShouldBeTrue();
        edited["mocked"]!.GetValue<bool>().ShouldBeTrue();
        edited["totalOccurrencesReplaced"]!.GetValue<int>().ShouldBe(1);
        unmatched.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        JsonNode.Parse(await unmatched.Content.ReadAsStringAsync())!["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        (await store.GetAsync(_viewer.TenantId, id, CancellationToken.None)).ShouldBeNull();
        (await store.GetAsync(_viewer.TenantId, kept, CancellationToken.None)).ShouldNotBeNull().CronExpression.ShouldBe("0 8 * * 1");
    }

    // A check's edit of a schedule is judged by the matching the schedules mount edits with, not the disk's: an
    // old text there twice has its first replaced, as the mount's own edit replaces it, so the check is mocked
    // where the page's real edit lands — and the schedule stays as it was until that real edit.
    [Fact]
    public async Task AChecksEditOfASchedule_IsJudgedAsTheSchedulesMountMatches()
    {
        var id = $"lawn-{Guid.NewGuid():N}"[..13];
        await using var agent = await AgentOverAsync(scheduling.McpEndpoint);
        var chores = new AppCallScope { Id = "abc123", Agent = "jonas", Writes = ["/schedules/jonas/**"] };
        var store = scheduling.Services.GetRequiredService<IScheduleStore>();
        JsonObject Edit() => new()
        {
            ["filePath"] = $"/schedules/jonas/{id}/schedule.json",
            ["edits"] = new JsonArray(new JsonObject { ["oldString"] = "water", ["newString"] = "feed" })
        };
        await OkAsync(agent.CallAsync(AppCalls.Operations.Create, chores, new JsonObject
        {
            ["filePath"] = $"/schedules/jonas/{id}",
            ["content"] = """{"prompt":"water the plants and water the lawn","cron":"0 8 * * 1"}"""
        }, _her));

        var mocked = await OkAsync(agent.CallAsync(AppCalls.Operations.Edit, chores, Edit(), assertion: null, callToken: TestCheckCalls.Of(SugaryServer.Her)));
        var unchanged = (await store.GetAsync(_viewer.TenantId, id, CancellationToken.None)).ShouldNotBeNull().Prompt;
        await OkAsync(agent.CallAsync(AppCalls.Operations.Edit, chores, Edit(), _her));

        mocked["mocked"]!.GetValue<bool>().ShouldBeTrue();
        unchanged.ShouldBe("water the plants and water the lawn");
        (await store.GetAsync(_viewer.TenantId, id, CancellationToken.None)).ShouldNotBeNull().Prompt.ShouldBe("feed the plants and water the lawn");
    }

    // A check's home watch is judged as a create on the watch mount — nothing of that id there yet — and
    // answered mocked; the home keeps no automation of it.
    [Fact]
    public async Task AChecksHomeWatch_IsNeverSet()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var home = await HomeWatchServer.StartAsync(cts.Token);
        await using var agent = await AgentOverAsync(home.Endpoint);
        var door = new AppCallScope { Id = "abc123", Agent = "jonas", Reads = ["/watchers"], Writes = ["/watchers/**"] };
        const string watch = """
            {"name":"Front door","triggers":[{"trigger":"state","entity_id":"binary_sensor.front_door","to":"on"}],
             "effects":[{"kind":"prompt","prompt":"Tell me the front door opened."}]}
            """;

        var mocked = await OkAsync(agent.CallAsync(AppCalls.Operations.Create, door,
            new JsonObject { ["filePath"] = "/watchers/front-door/watch.json", ["content"] = watch },
            assertion: null, callToken: TestCheckCalls.Of(SugaryServer.Her)));
        using var read = await agent.CallAsync(AppCalls.Operations.Read, door,
            new JsonObject { ["filePath"] = "/watchers/front-door/watch.json" }, _her);

        mocked["mocked"]!.GetValue<bool>().ShouldBeTrue();
        read.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        JsonNode.Parse(await read.Content.ReadAsStringAsync())!["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound);
    }

    // A "tell me when the door opens" app sets a home watch naming no delivery: the home keeps it naming none,
    // and its fire, posted as the home's automation renders a watch with none, runs as the viewer on the
    // default channels — what the agent signed, or the fire would act for nobody.
    [Fact]
    public async Task APagesHomeWatch_FiresAsItsViewer_DeliveredWhereTheDefaultSays()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var home = await HomeWatchServer.StartAsync(cts.Token);
        await using var agent = await AgentOverAsync(home.Endpoint);
        var door = new AppCallScope { Id = "abc123", Agent = "jonas", Reads = ["/watchers"], Writes = ["/watchers/**"] };
        const string watch = """
            {"name":"Front door","triggers":[{"trigger":"state","entity_id":"binary_sensor.front_door","to":"on"}],
             "effects":[{"kind":"prompt","prompt":"Tell me the front door opened."}]}
            """;

        await OkAsync(agent.CallAsync(AppCalls.Operations.Create, door,
            new JsonObject { ["filePath"] = "/watchers/front-door/watch.json", ["content"] = watch }, _her));
        var read = await OkAsync(agent.CallAsync(AppCalls.Operations.Read, door,
            new JsonObject { ["filePath"] = "/watchers/front-door/watch.json" }, _her));

        JsonNode.Parse(HaReadResult.Unnumbered(read["content"]!.GetValue<string>()))!["deliverTo"].ShouldBeNull();
        var fire = await home.FireAsync(new
        {
            watchId = "front-door",
            name = "Front door",
            agentId = "jonas",
            prompt = "Tell me the front door opened.",
            promptIndex = 0,
            entityId = "binary_sensor.front_door",
            toState = "on"
        }, cts.Token);
        fire.ReplyTo.ShouldBe(_defaultDelivery);
        (await TestDelegations.AdmitAsync(fire, "homeassistant")).ShouldBeOfType<FireAdmission.Delegated>()
            .Identity.Account.ShouldBe(_viewer);
    }

    private static async Task<AppCallsAgent> AgentOverAsync(string endpoint)
    {
        var households = new AgentHouseholds();
        households.Add(SugaryServer.Her.TenantId, new AgentDefinition
        {
            Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [endpoint], EnabledFeatures = ["filesystem"],
            WhitelistPatterns = ["domain__filesystem__*"]
        });
        return await AppCallsAgent.StartAsync(households);
    }

    private static async Task<JsonNode> OkAsync(Task<HttpResponseMessage> sent)
    {
        using var response = await sent;
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        return body;
    }
}