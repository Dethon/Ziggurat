using Domain.Channels;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Exceptions;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// The agent's process dies in the middle of a reply and another takes its place: nobody is left to end that reply, whose
// page waited on it for good (prod, 2026-12-29).
public sealed partial class ChatHubQueueTests
{
    [Fact]
    public async Task AReplyItsAgentDiedIn_EndsWithWhatHappened_OnceTheNextAgentIsThere()
    {
        var page = await AskedAsync("first");
        await StreamAsync("half an ans");

        await AgentPollsAsync("agent-2");

        await page.Ended;
        Turns(page.Chunks()).ShouldBe(["agent: half an ans", $"error: {TurnFailure.AgentRestarted}", "end"]);
        _streamService.IsStreaming(TopicId).ShouldBeFalse();
    }

    [Fact]
    public async Task WhatWaitedBehindALostReply_GoesBackToItsSenders_AndTheNextAgentIsToldToRunNoneOfIt()
    {
        var told = TellsOfReturns();
        var fran = HubFor(new SignedInCaller());
        var page = await AskedAsync("first");
        (await fran.EnqueueMessage(TopicId, "steer", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "queued", "c-3", null)).ShouldBeTrue();
        var steer = IdOf(await fran.GetQueue(TopicId), "steer");
        await fran.SteerQueued(TopicId, steer);

        var next = await AgentPollsAsync("agent-2");

        await page.Ended;
        next.Select(i => i.Cancel?.ReturnedTurnKeys?.Contains(steer)).ShouldBe([null, true]);
        (await fran.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["steer", "queued"]);
        await Eventually.Until(() => Snapshot(told).Count == 1, "their sender is told");
        (await fran.GetQueue(TopicId)).Items.ShouldBeEmpty();
    }

    // Sent while no agent was there, or to one that never read it: the next one runs it.
    [Fact]
    public async Task AMessageTheNextAgentFindsWaiting_IsAnsweredByIt()
    {
        var hub = HubFor(new SignedInCaller());
        var page = Read(hub.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await Eventually.Until(() => page.Said().Count == 1, "the message is on the stream");

        var next = await AgentPollsAsync("agent-2");
        await StreamAsync("an answer");
        await EndAsync();

        await page.Ended;
        next.Select(i => i.Message?.Content).ShouldBe(["first"]);
        page.Said().ShouldBe(["user: first", "agent: an answer"]);
    }

    // Its sender is still being vouched for, so no agent has it yet.
    [Fact]
    public async Task AQueuedMessageNoAgentWasSentYet_IsSentToTheNextOne()
    {
        var page = await AskedAsync("first");
        (await HubFor(CallerAs("marta", "session-2"), "Marta").EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        var vouching = _accounts.HoldNext();
        await EndAsync();
        await vouching.Asked;

        await AgentPollsAsync("agent-2");
        vouching.Answer();
        await Eventually.Until(() => page.Said().Contains("user: second"), "the second message starts");
        (await AgentPollsAsync("agent-2")).Select(i => i.Message?.Content).ShouldBe(["second"]);
        await StreamAsync("answer two");
        await EndAsync();

        await page.Ended;
        Turns(page.Chunks()).ShouldBe(["end", "user: second", "agent: answer two", "end"]);
    }

    // Gone from the hub for a while, over a lost network say, with its turns running all along.
    [Fact]
    public async Task AnAgentBackAfterAWhile_GoesOnWithItsReply()
    {
        var page = await AskedAsync("first");
        await StreamAsync("one, ");
        _inboxClock.Advance(TimeSpan.FromMinutes(10));

        await AgentPollsAsync("agent-1");
        await StreamAsync("two");
        await EndAsync();

        await page.Ended;
        page.Said().ShouldNotContain($"error: {TurnFailure.AgentRestarted}");
        Turns(page.Chunks()).ShouldBe(["agent: one, ", "agent: two", "end"]);
    }

    // Down for longer than its place in the inbox is kept for.
    [Fact]
    public async Task AReplyItsAgentDiedIn_EndsHoweverLongTheNextOneTook()
    {
        var page = await AskedAsync("first");
        await AgentPollsAsync("agent-1");
        _inboxClock.Advance(TimeSpan.FromHours(3));

        await AgentPollsAsync("agent-2");

        await page.Ended;
        Turns(page.Chunks()).ShouldBe([$"error: {TurnFailure.AgentRestarted}", "end"]);
    }

    private Task<IReadOnlyList<ChannelInboxItem>> AgentPollsAsync(string agent)
    {
        _agent = _agent.Poller == agent ? _agent : new PollerCursor(agent, 0);
        return PollAsync();
    }
}