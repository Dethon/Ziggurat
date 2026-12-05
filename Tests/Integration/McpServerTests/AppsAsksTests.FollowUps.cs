using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using McpServerApps.Asks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

public sealed partial class AppsAsksTests
{
    [Fact]
    public async Task AFollowUp_IsATurnOnTheSameConversation_AnsweredInIt_ItsOwnSchemaOrNone()
    {
        var host = _apps.Published("glucose", _id);
        var session = _apps.SessionFor(AppsServer.Her, host);
        var first = _apps.AskAsync(host, AskForCarbs, session);
        var opened = await NextTurnAsync(_agent);
        await ReplyAsync(opened, """{"grams":12}""");
        var conversation = await ConversationOfAsync(await first);

        var answer = _apps.AskAsync(host, FollowUp(conversation, "And with butter?"), session);
        var followUp = await NextTurnAsync(_agent);
        await ReplyAsync(followUp, "Still twelve.");

        conversation.ShouldBe(opened.ConversationId);
        followUp.ConversationId.ShouldBe(conversation);
        followUp.AgentId.ShouldBe("jonas");
        followUp.Content.ShouldBe("And with butter?");
        followUp.ResponseFormat.ShouldBeNull();
        followUp.TurnKey.ShouldNotBe(opened.TurnKey);
        using var response = await answer;
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        body["conversation"]!.GetValue<string>().ShouldBe(conversation);
        body["text"]!.GetValue<string>().ShouldBe("Still twelve.");
        body.ContainsKey("value").ShouldBeFalse();
    }

    // Only the app and viewer that opened it continue it; every other is refused alike, so the answer says
    // nothing of whose a conversation is or whether it was ever opened.
    [Theory]
    [InlineData("never opened")]
    [InlineData("another app's")]
    [InlineData("another viewer's")]
    public async Task AFollowUpOnAConversationNotTheAppsAndViewers_IsConversationExpired_BeforeAnyTurn(string whose)
    {
        var host = _apps.Published("glucose", _id);
        var conversation = await OpenedAsync(_apps, _agent, host, _apps.SessionFor(AppsServer.Her, host));
        var (asking, viewer) = whose switch
        {
            "another app's" => (_apps.Published("carbs", await InstructedAppAsync(_apps, "carbs")), AppsServer.Her),
            "another viewer's" => (host, AppsServer.Him),
            _ => (host, AppsServer.Her)
        };
        _apps.Spaces.Share(AppsServer.Her.TenantId, _id, approved: new AppReach());

        using var response = await _apps.AskAsync(asking,
            FollowUp(whose == "never opened" ? $"{conversation}x" : conversation, "And now?"), _apps.SessionFor(viewer, asking));

        await ShouldBeExpiredAsync(response);
        await NothingAskedAsync();
    }

    // The binding lasts the server's follow-up window after the conversation's last turn, each follow-up
    // starting it again.
    [Fact]
    public async Task AFollowUpPastTheWindowAfterTheLastTurn_IsConversationExpired_BeforeAnyTurn()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var apps = await AppsServer.StartAsync(services: s =>
            s.AddSingleton(sp => ActivatorUtilities.CreateInstance<AskConversations>(sp, (TimeProvider)clock)));
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);
        var conversation = await OpenedAsync(apps, agent, host, session);
        var window = apps.Settings.Asks.FollowUpWindow;

        clock.Advance(window - TimeSpan.FromMinutes(1));
        var kept = apps.AskAsync(host, FollowUp(conversation, "Still there?"), session);
        await ReplyAsync(agent, await NextTurnAsync(agent), "Yes.");
        (await kept).StatusCode.ShouldBe(HttpStatusCode.OK);
        clock.Advance(window);

        using var response = await apps.AskAsync(host, FollowUp(conversation, "And now?"), session);

        await ShouldBeExpiredAsync(response);
        await NothingAskedAsync(agent);
    }

    // The binding is kept in memory alone: a restarted server, over the same apps, continues nothing.
    [Fact]
    public async Task AFollowUpAfterTheServerRestarted_IsConversationExpired_BeforeAnyTurn()
    {
        var host = _apps.Published("glucose", _id);
        var conversation = await OpenedAsync(_apps, _agent, host, _apps.SessionFor(AppsServer.Her, host));
        await using var restarted = await AppsServer.StartAsync(configure: settings =>
        {
            CopyDirectory(_apps.Settings.StoragePath, settings.StoragePath);
            return settings;
        });
        var agent = await restarted.AgentAsync();

        using var response = await restarted.AskAsync(host, FollowUp(conversation, "And now?"),
            restarted.SessionFor(AppsServer.Her, host));

        await ShouldBeExpiredAsync(response);
        await NothingAskedAsync(agent);
    }
}