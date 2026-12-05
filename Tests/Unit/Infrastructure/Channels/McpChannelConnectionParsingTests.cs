using System.Text.Json;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Channels;
using Shouldly;

namespace Tests.Unit.Infrastructure.Channels;

public class McpChannelConnectionParsingTests
{
    private static JsonElement Json(string s) => JsonSerializer.Deserialize<JsonElement>(s);

    [Fact]
    public async Task HandleChannelMessageNotification_WithReplyToAndOrigin_ParsesThem()
    {
        var conn = new McpChannelConnection("scheduling");
        conn.HandleChannelMessageNotification(Json("""
        {
          "conversationId": "c1",
          "content": "run it",
          "sender": "scheduler",
          "agentId": "jonas",
          "replyTo": [{"channelId":"signalr","conversationId":null},{"channelId":"telegram","conversationId":"t-1"}],
          "origin": {"kind":"schedule","scheduleId":"morning-news"}
        }
        """));

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var msg in conn.Messages.WithCancellation(cts.Token))
        {
            msg.AgentId.ShouldBe("jonas");
            msg.ReplyTo!.Count.ShouldBe(2);
            msg.ReplyTo[0].ChannelId.ShouldBe("signalr");
            msg.ReplyTo[0].ConversationId.ShouldBeNull();
            msg.ReplyTo[1].ChannelId.ShouldBe("telegram");
            msg.ReplyTo[1].ConversationId.ShouldBe("t-1");
            msg.Origin!.Kind.ShouldBe(MessageOriginKind.Schedule);
            msg.Origin.ScheduleId.ShouldBe("morning-news");
            break;
        }
    }

    [Fact]
    public async Task HandleChannelMessageNotification_WithoutReplyToAndOrigin_LeavesThemNull()
    {
        var conn = new McpChannelConnection("signalr");
        conn.HandleChannelMessageNotification(Json("""
        {"conversationId":"c1","content":"hi","sender":"user"}
        """));

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var msg in conn.Messages.WithCancellation(cts.Token))
        {
            msg.ReplyTo.ShouldBeNull();
            msg.Origin.ShouldBeNull();
            break;
        }
    }

    [Fact]
    public async Task HandleChannelMessageNotification_WithMalformedPayload_WritesNothing()
    {
        var conn = new McpChannelConnection("signalr");
        conn.HandleChannelMessageNotification(Json("""{"sender":"user"}"""));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var read = async () =>
        {
            await foreach (var _ in conn.Messages.WithCancellation(cts.Token))
            {
                return;
            }
        };

        await Should.ThrowAsync<OperationCanceledException>(read);
    }

    // The notification is mapped field by field, so each optional field is one a mapping can drop.
    [Fact]
    public async Task HandleChannelMessageNotification_EachOptionalField_IsMappedOntoChannelMessage()
    {
        var conn = new McpChannelConnection("signalr");
        conn.HandleChannelMessageNotification(Json("""
        {"conversationId":"conv-1","sender":"fran","content":"hi","location":"the office","satelliteId":"kitchen-01",
         "assertion":"header.payload.signature","checkCallToken":"call.token.signature",
         "householdId":"fedcba9876543210fedcba9876543210","rerunOf":"entry-7","continuation":true,"steer":true,
         "configPatch":{"model":"z-ai/glm-5.2","reasoningEffort":"low"},"reviewCopy":{"title":"Meal estimate"}}
        """));

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var msg in conn.Messages.WithCancellation(cts.Token))
        {
            msg.Location.ShouldBe("the office");
            msg.SatelliteId.ShouldBe("kitchen-01");
            msg.Assertion.ShouldBe("header.payload.signature");
            msg.CheckCallToken.ShouldBe("call.token.signature");
            msg.HouseholdId.ShouldBe("fedcba9876543210fedcba9876543210");
            msg.RerunOf.ShouldBe("entry-7");
            msg.Continuation.ShouldBeTrue();
            msg.Steer.ShouldBeTrue();
            msg.ConfigPatch.ShouldNotBeNull().Model.ShouldBe("z-ai/glm-5.2");
            msg.ConfigPatch.ReasoningEffort.ShouldBe("low");
            msg.ReviewCopy.ShouldNotBeNull().Title.ShouldBe("Meal estimate");
            break;
        }
    }

    [Fact]
    public async Task HandleChannelMessageNotification_WithResponseFormat_MapsItOntoChannelMessage()
    {
        var conn = new McpChannelConnection("sugary");
        conn.HandleChannelMessageNotification(Json("""
        {"conversationId":"conv-1","sender":"app","content":"paella","responseFormat":{"name":"meal_estimate","schema":{"type":"object","properties":{"carbs":{"type":"number"}},"required":["carbs"],"additionalProperties":false}}}
        """));

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var msg in conn.Messages.WithCancellation(cts.Token))
        {
            msg.ResponseFormat.ShouldNotBeNull();
            msg.ResponseFormat.Name.ShouldBe("meal_estimate");
            msg.ResponseFormat.Schema.GetProperty("required")[0].GetString().ShouldBe("carbs");
            break;
        }
    }

    // The wire the apps server writes: camelCase, as every other field of the notification.
    [Fact]
    public async Task HandleChannelMessageNotification_WithAnAppTurn_MapsItOntoChannelMessage()
    {
        var conn = new McpChannelConnection("apps");
        conn.HandleChannelMessageNotification(Json("""
        {"conversationId":"ask-1","sender":"app","content":"how many carbs?","agentId":"jonas","turnKey":"t-1",
         "appTurn":{"appId":"a1b2c3","instructions":"You estimate carbs.","servers":[]}}
        """));

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var msg in conn.Messages.WithCancellation(cts.Token))
        {
            var app = msg.AppTurn.ShouldNotBeNull();
            app.AppId.ShouldBe("a1b2c3");
            app.Instructions.ShouldBe("You estimate carbs.");
            app.Servers.ShouldBeEmpty();
            msg.ChannelId.ShouldBe("apps");
            break;
        }
    }
}