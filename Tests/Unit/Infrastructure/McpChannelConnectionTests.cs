using System.Text.Json;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Channels;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class McpChannelConnectionTests
{
    [Fact]
    public async Task HandleNotification_WritesChannelMessage()
    {
        var sut = new McpChannelConnection("ch-1");
        var payload = JsonSerializer.SerializeToElement(new
        {
            conversationId = "conv-42",
            content = "Hello from MCP",
            sender = "user@test",
            agentId = "agent-7"
        });

        sut.HandleChannelMessageNotification(payload);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var messages = sut.Messages;
        await foreach (var msg in messages.WithCancellation(cts.Token))
        {
            msg.ConversationId.ShouldBe("conv-42");
            msg.Content.ShouldBe("Hello from MCP");
            msg.Sender.ShouldBe("user@test");
            msg.ChannelId.ShouldBe("ch-1");
            msg.AgentId.ShouldBe("agent-7");
            break;
        }
    }

    // A chat-client turn names the person's account beside the channel's own user id, and the
    // account is what everything keyed by a person reads once it moves over, so it must survive the
    // hop as the channel spelled it.
    [Fact]
    public async Task HandleNotification_CarriesThePrincipalsAccount()
    {
        var sut = new McpChannelConnection("signalr");
        var payload = JsonSerializer.SerializeToElement(new
        {
            conversationId = "7:42",
            content = "hello",
            sender = "Fran",
            principal = new
            {
                channelId = "signalr",
                userId = "0123456789abcdef0123456789abcdef",
                account = new { tenantId = "fedcba9876543210fedcba9876543210", userId = "0123456789abcdef0123456789abcdef" }
            }
        });

        sut.HandleChannelMessageNotification(payload);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var msg in sut.Messages.WithCancellation(cts.Token))
        {
            msg.Principal.ShouldBe(new Principal(
                "signalr",
                "0123456789abcdef0123456789abcdef",
                new Account("fedcba9876543210fedcba9876543210", "0123456789abcdef0123456789abcdef")));
            break;
        }
    }

    // A deleted conversation's second notice stops nothing — the stop came before it — and only
    // has the agent look at what its servers still keep.
    [Fact]
    public async Task HandleCancelNotification_ThatSaysTheConversationIsGone_StartsALookAndNoCancel()
    {
        var looks = new List<string>();
        var sut = new McpChannelConnection("ch-3") { ConversationGone = looks.Add };

        sut.HandleChannelCancelNotification(JsonSerializer.SerializeToElement(
            new ChannelCancelNotification { ConversationId = "conv-77", ConversationGone = true },
            ChannelProtocol.SerializerOptions));

        sut.HandleChannelCancelNotification(JsonSerializer.SerializeToElement(new { conversationId = "conv-78" }));

        looks.ShouldBe(["conv-77"]);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var first in sut.Messages.WithCancellation(cts.Token))
        {
            first.ConversationId.ShouldBe("conv-78");
            break;
        }
    }

    [Fact]
    public async Task HandleCancelNotification_WritesSyntheticCancelMessage()
    {
        var sut = new McpChannelConnection("ch-3");
        var payload = JsonSerializer.SerializeToElement(new
        {
            conversationId = "conv-77",
            agentId = "agent-9"
        });

        sut.HandleChannelCancelNotification(payload);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var msg in sut.Messages.WithCancellation(cts.Token))
        {
            msg.ConversationId.ShouldBe("conv-77");
            msg.Content.ShouldBe("/cancel");
            msg.ChannelId.ShouldBe("ch-3");
            msg.AgentId.ShouldBe("agent-9");
            msg.ReturnedTurnKeys.ShouldBeNull();
            break;
        }
    }

    // A stop that handed messages back to their senders names their turn keys, so the agent keeps no
    // turn of theirs; a field a later hub adds is ignored rather than failing the cancel.
    [Fact]
    public async Task HandleCancelNotification_CarriesTheTurnKeysTheStopReturned_AndIgnoresWhatItDoesNotKnow()
    {
        var sut = new McpChannelConnection("ch-3");
        var payload = JsonSerializer.SerializeToElement(new
        {
            conversationId = "conv-77",
            agentId = "agent-9",
            returnedTurnKeys = new[] { "steer-1", "queued-2" },
            somethingLater = 1
        });

        sut.HandleChannelCancelNotification(payload);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var msg in sut.Messages.WithCancellation(cts.Token))
        {
            msg.Content.ShouldBe("/cancel");
            msg.ReturnedTurnKeys.ShouldBe(["steer-1", "queued-2"]);
            break;
        }
    }

    // A stop that handed nothing back still says so, as an empty list: the agent reads it as a hub that
    // accounts for every steer it was sent, so a steer it does not name was drawn and is kept, where a
    // cancel naming nothing at all (a hub from before) leaves it dropping whatever waited.
    [Fact]
    public async Task HandleCancelNotification_KeepsAnEmptyListOfReturnedKeys_ApartFromNone()
    {
        var sut = new McpChannelConnection("ch-3");
        sut.HandleChannelCancelNotification(JsonSerializer.SerializeToElement(
            new ChannelCancelNotification { ConversationId = "conv-77", ReturnedTurnKeys = [] },
            ChannelProtocol.SerializerOptions));

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await foreach (var msg in sut.Messages.WithCancellation(cts.Token))
        {
            msg.ReturnedTurnKeys.ShouldNotBeNull().ShouldBeEmpty();
            break;
        }
    }
}