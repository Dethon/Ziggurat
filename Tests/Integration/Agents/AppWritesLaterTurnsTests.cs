using System.Net;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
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
        var chores = new AppReadScope { Id = "abc123", Agent = "jonas", Writes = ["/schedules/jonas/**"] };

        await OkAsync(agent.ReadAsync(AppReads.Operations.Create, chores, new JsonObject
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

    // A "tell me when the door opens" app sets a home watch naming no delivery: the home keeps it naming none,
    // and its fire, posted as the home's automation renders a watch with none, runs as the viewer on the
    // default channels — what the agent signed, or the fire would act for nobody.
    [Fact]
    public async Task APagesHomeWatch_FiresAsItsViewer_DeliveredWhereTheDefaultSays()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var home = await HomeWatchServer.StartAsync(cts.Token);
        await using var agent = await AgentOverAsync(home.Endpoint);
        var door = new AppReadScope { Id = "abc123", Agent = "jonas", Reads = ["/watchers"], Writes = ["/watchers/**"] };
        const string watch = """
            {"name":"Front door","triggers":[{"trigger":"state","entity_id":"binary_sensor.front_door","to":"on"}],
             "effects":[{"kind":"prompt","prompt":"Tell me the front door opened."}]}
            """;

        await OkAsync(agent.ReadAsync(AppReads.Operations.Create, door,
            new JsonObject { ["filePath"] = "/watchers/front-door/watch.json", ["content"] = watch }, _her));
        var read = await OkAsync(agent.ReadAsync(AppReads.Operations.Read, door,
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

    private static async Task<AppReadsAgent> AgentOverAsync(string endpoint)
    {
        var households = new AgentHouseholds();
        households.Add(SugaryServer.Her.TenantId, new AgentDefinition
        {
            Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [endpoint], EnabledFeatures = ["filesystem"],
            WhitelistPatterns = ["domain__filesystem__*"]
        });
        return await AppReadsAgent.StartAsync(households);
    }

    private static async Task<JsonNode> OkAsync(Task<HttpResponseMessage> sent)
    {
        using var response = await sent;
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        return body;
    }
}