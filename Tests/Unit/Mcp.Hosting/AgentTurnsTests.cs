using Domain.DTOs;
using Domain.DTOs.Channel;
using Mcp.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.Mcp.Hosting;

// A channel server that waits on the agent sends a turn under a key of its own and is handed the
// whole reply to that key alone: the last message's text, or why there is none.
public sealed class AgentTurnsTests
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);

    private readonly ChannelInboxProbe _agent = new("test", DeliveryPolicy.GateOnLive);
    private readonly AgentTurns _turns;

    public AgentTurnsTests() => _turns = new AgentTurns(_agent.Emitter, NullLogger<AgentTurns>.Instance);

    [Fact]
    public async Task ATurn_IsSentUnderAKeyOfItsOwn_AndAnsweredByItsLastMessage()
    {
        var reply = Send();
        var turnKey = (await _agent.FirstAsync(_wait)).TurnKey!;

        Reply(turnKey, "messageA", "Let me look.");
        Reply("another-turn", "messageX", "Not this one.");
        Reply(turnKey, "messageB", "The ");
        Reply(turnKey, "messageB", "answer.");
        Reply(turnKey, null, "", ReplyContentType.StreamComplete, isComplete: true);

        (await reply.WaitAsync(_wait)).ShouldBe(new TurnReply.Answered("The answer."));
    }

    [Fact]
    public async Task AnError_IsTheTurnFailing()
    {
        var reply = Send();
        var turnKey = (await _agent.FirstAsync(_wait)).TurnKey!;

        Reply(turnKey, null, "refused", ReplyContentType.Error);
        Reply(turnKey, null, "", ReplyContentType.StreamComplete, isComplete: true);

        (await reply.WaitAsync(_wait)).ShouldBe(new TurnReply.Failed("refused"));
    }

    // What a check's ask wrote nowhere comes as chunks of its own beside the text, and rides the reply whatever
    // the turn came to — a failure after the writes included, since the error ends the wait. A chunk that is no
    // list of writes says none rather than losing the answer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChecksMockedWrites_RideItsReply_AnsweredOrFailed(bool failed)
    {
        var reply = Send();
        var turnKey = (await _agent.FirstAsync(_wait)).TurnKey!;

        Reply(turnKey, null, """[{"operation":"create","path":"/timers/pasta/timer.json","mocked":true}]""", ReplyContentType.MockedWrites);
        Reply(turnKey, null, "not writes", ReplyContentType.MockedWrites);
        Reply(turnKey, null, """[{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["on"],"mocked":true}]""", ReplyContentType.MockedWrites);
        Reply(turnKey, "messageA", failed ? "refused" : "Done.", failed ? ReplyContentType.Error : ReplyContentType.Text);
        Reply(turnKey, null, "", ReplyContentType.StreamComplete, isComplete: true);

        var answered = await reply.WaitAsync(_wait);
        answered.ShouldBeOfType(failed ? typeof(TurnReply.Failed) : typeof(TurnReply.Answered));
        answered.MockedWrites.Select(w => (w.Operation, w.Path, string.Join(' ', w.Args ?? []))).ShouldBe(
        [
            ("create", "/timers/pasta/timer.json", ""),
            ("run", "/ha/light.kitchen/turn_on", "on")
        ]);
    }

    [Fact]
    public async Task ATurnThatEndsWithNoText_IsUnanswered()
    {
        var reply = Send();
        var turnKey = (await _agent.FirstAsync(_wait)).TurnKey!;

        Reply(turnKey, null, "", ReplyContentType.StreamComplete, isComplete: true);

        (await reply.WaitAsync(_wait)).ShouldBe(new TurnReply.Unanswered());
    }

    [Fact]
    public async Task ATurnNobodyPollsFor_IsNotListening()
    {
        var nobody = new ChannelInboxProbe("test", DeliveryPolicy.GateOnLive, live: false);
        var turns = new AgentTurns(nobody.Emitter, NullLogger<AgentTurns>.Instance);

        (await turns.SendAsync(Message(), _wait, TimeProvider.System, CancellationToken.None))
            .ShouldBe(new TurnReply.NotListening());
    }

    // Messages are grouped by conversation and agent, so a cancel naming no agent never reaches the turn
    // of a message that named one; one that named none is cancelled as it always was.
    [Theory]
    [InlineData("jonas")]
    [InlineData(null)]
    public async Task AnAbandonedTurn_IsCancelled_NamingTheAgentItsMessageNamed(string? agentId)
    {
        using var abandon = new CancellationTokenSource();
        var reply = _turns.SendAsync(Message() with { AgentId = agentId }, _wait, TimeProvider.System, abandon.Token);
        await _agent.FirstAsync(_wait);

        await abandon.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(reply);
        var cancel = _agent.Cancels().ShouldHaveSingleItem();
        cancel.ConversationId.ShouldBe("conversation");
        cancel.AgentId.ShouldBe(agentId);
    }

    [Fact]
    public async Task ATurnThatOutlivesItsWait_IsCancelled_NamingTheAgentItsMessageNamed()
    {
        var clock = new ArmedClock();
        var reply = _turns.SendAsync(Message() with { AgentId = "jonas" }, _wait, clock, CancellationToken.None);
        await _agent.FirstAsync(_wait);

        await clock.AdvancePastAsync(_wait);

        (await reply.WaitAsync(_wait)).ShouldBe(new TurnReply.TimedOut());
        _agent.Cancels().ShouldHaveSingleItem().AgentId.ShouldBe("jonas");
    }

    private Task<TurnReply> Send() => _turns.SendAsync(Message(), _wait, TimeProvider.System, CancellationToken.None);

    private static ChannelMessageNotification Message() => new()
    {
        ConversationId = "conversation", Sender = "someone", Content = "a question", Timestamp = DateTimeOffset.UnixEpoch
    };

    private void Reply(
        string turnKey, string? messageId, string content, ReplyContentType type = ReplyContentType.Text,
        bool isComplete = false) =>
        _turns.Receive(new SendReplyParams
        {
            ConversationId = "conversation",
            Content = content,
            ContentType = type,
            IsComplete = isComplete,
            MessageId = messageId,
            TurnKey = turnKey
        });
}