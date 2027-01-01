using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Hub;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.State;

// Whether a conversation asks its person for approvals is theirs, kept at the hub: read as the conversation is
// opened, told while it is open, and set from the menu, before the first message too.
public sealed class ApprovalWaiverTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpeningAConversation_ShowsWhatTheHubSays_AskedByConversation(bool waived)
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("GetApprovalsWaived", waived);

        Seed(client);

        await TestChat.Eventually(() => Calls(transport, "GetApprovalsWaived").Count == 1);
        await TestChat.Eventually(() => Waived(client) == waived);
        Calls(transport, "GetApprovalsWaived").Single().ShouldBe(["agent-1", 10L, "topic-1"]);
    }

    [Fact]
    public async Task SettingIt_ShowsAtOnce_AndTellsTheHub()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client);

        client.Dispatcher.Dispatch(new WaiveApprovals("topic-1", true));

        Waived(client).ShouldBeTrue();
        await TestChat.Eventually(() => Calls(transport, "SetApprovalsWaived").Count == 1);
        client.Dispatcher.Dispatch(new WaiveApprovals("topic-1", false));

        Waived(client).ShouldBeFalse();
        await TestChat.Eventually(() => Calls(transport, "SetApprovalsWaived").Count == 2);
        Calls(transport, "SetApprovalsWaived").ShouldBe([["agent-1", 10L, "topic-1", true], ["agent-1", 10L, "topic-1", false]]);
    }

    // A switch shown on is one the agent goes by.
    [Fact]
    public async Task WhatTheHubDidNotTake_IsUndone_InItsWords()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client);
        transport.Answer("SetApprovalsWaived", _ => throw new HubException(
            $"An unexpected error occurred. HubException: {TopicRefusals.NoSuchConversation}"));

        client.Dispatcher.Dispatch(new WaiveApprovals("topic-1", true));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Toasts.State.Toasts.Single().Message.ShouldBe(TopicRefusals.NoSuchConversation);
        Waived(client).ShouldBeFalse();
    }

    // Set or told while an answer is on its way: what was asked before it says what was.
    [Fact]
    public async Task AnAnswerAskedForBeforeItWasSet_TurnsNothingBack()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("GetApprovalsWaived", _ =>
        {
            client.Dispatcher.Dispatch(new WaiveApprovals("topic-1", true));
            return false;
        });

        Seed(client);

        await TestChat.Eventually(() => Calls(transport, "SetApprovalsWaived").Count == 1);
        await Eventually.Settle();
        Waived(client).ShouldBeTrue();
    }

    [Fact]
    public async Task ToldByTheHub_ItIsShown_InWhicheverConversation()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        Seed(client);

        client.Service<IHubEventDispatcher>().HandleApprovalsWaived(new ApprovalsWaivedNotification("topic-2", true));

        client.Service<ApprovalWaiverStore>().State.Of("topic-2").ShouldBeTrue();
        Waived(client).ShouldBeFalse();
    }

    // Kept at the hub before the first message goes out, so the first turn already asks nothing; and it is that
    // conversation's, not the one begun after it.
    [Fact]
    public async Task SetBeforeAConversationIsBegun_ItIsBegunSo_AndTheNextIsNot()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client);
        client.Dispatcher.Dispatch(new SelectTopic(null));
        client.Dispatcher.Dispatch(new WaiveApprovals(null, true));
        transport.Answer("GetApprovalsWaived", true);

        var begun = await BeginAsync(client);

        Calls(transport, "SetApprovalsWaived").ShouldBe([[begun.AgentId, begun.ChatId, begun.TopicId, true]]);
        transport.Calls.Select(c => c.MethodName).Where(m => m is "SaveTopic" or "SetApprovalsWaived")
            .ShouldBe(["SaveTopic", "SetApprovalsWaived"]);
        client.Service<ApprovalWaiverStore>().State.Of(begun.TopicId).ShouldBeTrue();
        client.Service<ApprovalWaiverStore>().State.NextWaived.ShouldBeFalse();

        client.Dispatcher.Dispatch(new SelectTopic(null));
        await BeginAsync(client);

        Calls(transport, "SetApprovalsWaived").Count.ShouldBe(1);
    }

    // Set for a conversation never begun, it is not found on some other day.
    [Fact]
    public async Task OpeningAnotherConversation_DropsWhatTheNextOneWouldBegunWith()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        Seed(client);
        client.Dispatcher.Dispatch(new SelectTopic(null));
        client.Dispatcher.Dispatch(new WaiveApprovals(null, true));

        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));

        client.Service<ApprovalWaiverStore>().State.NextWaived.ShouldBeFalse();
        Waived(client).ShouldBeFalse();
    }

    // A hub that will not take it loses the person nothing they wrote: the conversation is begun and asks.
    [Fact]
    public async Task RefusedForANewConversation_ItIsBegunAllTheSame_AndThePersonIsTold()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client);
        client.Dispatcher.Dispatch(new SelectTopic(null));
        client.Dispatcher.Dispatch(new WaiveApprovals(null, true));
        transport.Answer("SetApprovalsWaived", _ => throw new HubException("Method does not exist."));

        var begun = await BeginAsync(client);

        client.Service<ApprovalWaiverStore>().State.Of(begun.TopicId).ShouldBeFalse();
        client.Toasts.State.Toasts.ShouldHaveSingleItem();
    }

    // The card offers it to whoever it would be waived for, and never on a call as them on a site, which is asked
    // about whatever they waived.
    [Theory]
    [InlineData("fran", null, true)]
    [InlineData("fran", ExecScreenCodes.Destructive, true)]
    [InlineData("fran", ExecScreenCodes.AsPerson, false)]
    [InlineData("fran", ExecScreenCodes.EachTime, false)]
    [InlineData("laura", null, false)]
    [InlineData(null, null, false)]
    public void TheCard_OffersToWaive_OnlyWhatAWaiverAnswers(string? asker, string? screen, bool offers)
    {
        var request = new ToolApprovalRequest("m", "mcp__shop__buy", new Dictionary<string, object?>())
        {
            Screen = screen is null ? null : [screen]
        };
        var state = new ApprovalState { Pending = [new PendingApproval("topic-1", new ToolApprovalRequestMessage("a", [request], asker))] };

        ApprovalCard.Of(state, "fran").ShouldNotBeNull().MayWaive.ShouldBe(offers);
    }

    // Asked about each time, a call is answered for this once: the card offers a yes and a no.
    [Theory]
    [InlineData(null, true)]
    [InlineData(ExecScreenCodes.AsPerson, true)]
    [InlineData(ExecScreenCodes.EachTime, false)]
    public void TheCard_OffersToRemember_UnlessTheCallIsAskedAboutEachTime(string? screen, bool offers)
    {
        var request = new ToolApprovalRequest("m", "mcp__post__send", new Dictionary<string, object?>())
        {
            Screen = screen is null ? null : [screen]
        };
        var state = new ApprovalState { Pending = [new PendingApproval("topic-1", new ToolApprovalRequestMessage("a", [request], "fran"))] };

        ApprovalCard.Of(state, "fran").ShouldNotBeNull().MayRemember.ShouldBe(offers);
    }

    private static async Task<StoredTopic> BeginAsync(ScriptedChatClient client) =>
        (await client.Service<NewConversation>().StartWithWordsAsync("hello", client.Service<OpenConversation>().Shown))
        .ShouldBeOfType<ConversationStart.Started>().Topic;

    private static bool Waived(ScriptedChatClient client) => client.Service<ApprovalWaiverStore>().State.Of("topic-1");

    private static IReadOnlyList<object?[]> Calls(FakeHubConnection transport, string method) =>
        [.. transport.Calls.Where(c => c.MethodName == method).Select(c => c.Arguments.ToArray())];

    private static void Seed(ScriptedChatClient client)
    {
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([
            StoredTopic.FromMetadata(TestChat.Topic("topic-1") with { OwnerId = "fran", TenantId = "home" })
        ]));
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
    }
}