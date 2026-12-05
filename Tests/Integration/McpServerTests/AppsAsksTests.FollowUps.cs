using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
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