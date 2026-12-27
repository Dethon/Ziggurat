using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Metrics;
using Domain.Monitor;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// A reply whose channel pauses partway: a household's own, whose tunnel has dropped and may come back.
// It is waited for only where nobody else is waiting for the same reply.
public class ReplyDispatcherPauseTests
{
    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(5);

    private readonly RecordingMetricsPublisher _metrics = new();
    private readonly ReplyDispatcher _dispatcher = new(NullLogger.Instance);

    [Fact]
    public async Task ATurnsOnlyTarget_IsWaitedFor_AndThenSentTheReplyWhole()
    {
        var link = new Link();
        var back = Gate();
        var voice = new FakeChannelConnection { ChannelId = "voice", Link = link, HoldReply = _ => back.Task };
        var turn = TurnOf(voice);
        link.Drop();

        var first = DeliverAsync(turn, "one");
        await Eventually.Settle();
        first.IsCompleted.ShouldBeFalse();
        back.SetResult();
        await first.WaitAsync(_promptly);
        await DeliverAsync(turn, "two");
        await CompleteAsync(turn);

        Sent(voice).ShouldBe(["one", "two", "<end>"]);
        Failures().ShouldBeEmpty();
    }

    // Skipped from then on, though it comes back while the reply is still going: what came next would
    // follow a gap. Its end is still sent, once, so nothing there stays open.
    [Fact]
    public async Task OneOfSeveralThatIsPaused_IsLeftBehind_AndTheOthersAreSentAllOfIt()
    {
        var link = new Link();
        var voice = new FakeChannelConnection { ChannelId = "voice", Link = link };
        var webchat = new FakeChannelConnection { ChannelId = "signalr" };
        var turn = TurnOf(voice, webchat);

        await DeliverAsync(turn, "one");
        link.Drop();
        await DeliverAsync(turn, "two").WaitAsync(_promptly);
        link.Return();
        await DeliverAsync(turn, "three").WaitAsync(_promptly);
        await CompleteAsync(turn).WaitAsync(_promptly);

        Sent(webchat).ShouldBe(["one", "two", "three", "<end>"]);
        await Eventually.Until(() => Sent(voice).Count == 2, "its reply is ended");
        await Eventually.Settle();
        Sent(voice).ShouldBe(["one", "<end>"]);
        Failures().ShouldHaveSingleItem().ShouldContain("voice");
    }

    // A pause is often noticed only during a send. The turn goes on while the others still stream, and
    // what was being sent is not called off, since it may have arrived: the end follows it.
    [Fact]
    public async Task OneOfSeveralThatPausesDuringASend_HoldsUpNobody_AndIsEndedAfterIt()
    {
        var link = new Link();
        var back = Gate();
        var voice = new FakeChannelConnection
        {
            ChannelId = "voice", Link = link, HoldReply = reply => reply.Content == "two" ? back.Task : Task.CompletedTask
        };
        var webchat = new FakeChannelConnection { ChannelId = "signalr" };
        var turn = TurnOf(voice, webchat);

        await DeliverAsync(turn, "one");
        var second = DeliverAsync(turn, "two");
        await Eventually.Settle();
        second.IsCompleted.ShouldBeFalse("nobody knows yet");
        link.Drop();
        await second.WaitAsync(_promptly);
        await DeliverAsync(turn, "three").WaitAsync(_promptly);
        await CompleteAsync(turn).WaitAsync(_promptly);

        Sent(webchat).ShouldBe(["one", "two", "three", "<end>"]);
        await Eventually.Settle();
        Sent(voice).ShouldBe(["one"]);
        link.Return();
        back.SetResult();
        await Eventually.Until(() => Sent(voice).Count == 3, "its reply is ended");
        Sent(voice).ShouldBe(["one", "two", "<end>"]);
        Failures().ShouldHaveSingleItem();
    }

    // A schedule delivered to the page and aloud: a pause while its tools ran, when a page alone has anything to be
    // sent, lost the announcement. A call is only a cue to a channel told no answers, so one missed is no gap.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallMissedByAChannelToldNoAnswers_LeavesItNotBehind(bool noticedDuringTheSend)
    {
        var link = new Link();
        var back = Gate();
        var voice = new FakeChannelConnection
        {
            ChannelId = "voice", Link = link, ShowsToolCalls = true, ShowsToolResults = false,
            HoldReply = reply => reply.ContentType is ReplyContentType.ToolCall ? back.Task : Task.CompletedTask
        };
        var webchat = new FakeChannelConnection { ChannelId = "signalr", ShowsToolCalls = true };
        var turn = TurnOf(voice, webchat);
        await DeliverAsync(turn, "one");
        if (!noticedDuringTheSend)
        {
            link.Drop();
        }

        var call = _dispatcher.DeliverUpdateAsync(
            Update(new FunctionCallContent("call-1", "lookup")), turn, CancellationToken.None);
        link.Drop();
        await call.WaitAsync(_promptly);
        link.Return();
        await DeliverAsync(turn, "two").WaitAsync(_promptly);
        await CompleteAsync(turn).WaitAsync(_promptly);

        Sent(voice).ShouldBe(["one", "two", "<end>"]);
        webchat.SentReplies.Count.ShouldBe(4);
        Failures().ShouldBeEmpty();
    }

    // One that draws a call with its answer would draw what came later after a gap.
    [Fact]
    public async Task ACallMissedByAChannelThatDrawsIt_LeavesItBehind()
    {
        var link = new Link();
        var page = new FakeChannelConnection { ChannelId = "page", Link = link, ShowsToolCalls = true };
        var turn = TurnOf(page, new FakeChannelConnection { ChannelId = "signalr" });
        link.Drop();

        await _dispatcher.DeliverUpdateAsync(
            Update(new FunctionCallContent("call-1", "lookup")), turn, CancellationToken.None).WaitAsync(_promptly);
        link.Return();
        await DeliverAsync(turn, "one").WaitAsync(_promptly);

        Sent(page).ShouldBeEmpty();
        Failures().ShouldHaveSingleItem().ShouldContain("page");
    }

    // The last thing being sent may be the end itself, which is then not sent again.
    [Fact]
    public async Task OneThatPausesWhileItsReplyIsBeingEnded_IsEndedOnce()
    {
        var link = new Link();
        var back = Gate();
        var voice = new FakeChannelConnection
        {
            ChannelId = "voice", Link = link, HoldReply = reply => reply.IsComplete ? back.Task : Task.CompletedTask
        };
        var turn = TurnOf(voice, new FakeChannelConnection { ChannelId = "signalr" });

        await DeliverAsync(turn, "one");
        var ending = CompleteAsync(turn);
        link.Drop();
        await ending.WaitAsync(_promptly);
        back.SetResult();

        await Eventually.Until(() => Sent(voice).Count == 2, "its reply is ended");
        await Eventually.Settle();
        Sent(voice).ShouldBe(["one", "<end>"]);
    }

    // What was being sent may fail with the tunnel, which nobody is waiting on any more. The end is still
    // tried, and fails alone.
    [Fact]
    public async Task OneWhoseTunnelThenCloses_FailsAlone()
    {
        var link = new Link();
        var closed = Gate();
        var tried = 0;
        var voice = new FakeChannelConnection
        {
            ChannelId = "voice",
            Link = link,
            HoldReply = async _ =>
            {
                await closed.Task;
                Interlocked.Increment(ref tried);
                throw new InvalidOperationException("its tunnel closed");
            }
        };
        var webchat = new FakeChannelConnection { ChannelId = "signalr" };
        var turn = TurnOf(voice, webchat);

        var first = DeliverAsync(turn, "one");
        link.Drop();
        await first.WaitAsync(_promptly);
        await CompleteAsync(turn).WaitAsync(_promptly);
        closed.SetResult();

        await Eventually.Until(() => Volatile.Read(ref tried) == 2, "both have been tried");
        Sent(webchat).ShouldBe(["one", "<end>"]);
        Failures().ShouldHaveSingleItem("it was said when it was left behind");
    }

    // A connection that is replaced cancels what it was sending, which nobody asked for. It is that
    // channel's failure, and the reply goes on everywhere else: only the turn's own token is a stop.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASendItsOwnChannelCancelled_IsThatChannelsFailureAlone(bool overALink)
    {
        var voice = new FakeChannelConnection
        {
            ChannelId = "voice",
            Link = overALink ? new Link() : null,
            HoldReply = reply => reply.Content == "two" ? Task.FromCanceled(new CancellationToken(true)) : Task.CompletedTask
        };
        var webchat = new FakeChannelConnection { ChannelId = "signalr" };
        var turn = TurnOf(voice, webchat);

        await DeliverAsync(turn, "one");
        await DeliverAsync(turn, "two");
        await DeliverAsync(turn, "three");
        await CompleteAsync(turn);

        Sent(webchat).ShouldBe(["one", "two", "three", "<end>"]);
        Sent(voice).ShouldBe(["one", "three", "<end>"]);
        Failures().ShouldHaveSingleItem();
    }

    // Stopping is not a pause: it ends the send, and says so.
    [Fact]
    public async Task AStopDuringASend_IsTheStopItIs()
    {
        var voice = new FakeChannelConnection { ChannelId = "voice", Link = new Link(), HoldReply = _ => Gate().Task };
        using var stop = new CancellationTokenSource();

        var sending = _dispatcher.DeliverUpdateAsync(
            Update(new TextContent("one")), TurnOf(voice, new FakeChannelConnection { ChannelId = "signalr" }), stop.Token);
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(sending.WaitAsync(_promptly));
        Failures().ShouldBeEmpty();
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Turn TurnOf(params FakeChannelConnection[] channels) => new(
        new ChannelMessage { ConversationId = "conv-1", Content = "hello", Sender = "fran", ChannelId = channels[0].ChannelId },
        [.. channels.Select(channel => new DeliveryTarget(channel, $"conv-{channel.ChannelId}"))],
        _metrics.MeasureLatency(LatencyStage.FirstReply),
        "turn-1",
        _metrics);

    private static AgentResponseUpdate Update(AIContent content) => new() { Contents = [content] };

    private Task DeliverAsync(Turn turn, string text) =>
        _dispatcher.DeliverUpdateAsync(Update(new TextContent(text)), turn, CancellationToken.None);

    private Task CompleteAsync(Turn turn) =>
        _dispatcher.DeliverUpdateAsync(Update(new StreamCompleteContent()), turn, CancellationToken.None);

    private static IReadOnlyList<string> Sent(FakeChannelConnection channel) =>
        [.. channel.SentReplies.Select(r => r.IsComplete ? "<end>" : r.Content)];

    private IReadOnlyList<string> Failures() => [.. _metrics.Published.OfType<ErrorEvent>().Select(e => e.Message)];

    private sealed class Link : IChannelLink
    {
        private volatile TaskCompletionSource _dropped = Gate();

        public bool IsConnected => !_dropped.Task.IsCompleted;

        public void Drop() => _dropped.TrySetResult();

        public void Return() => _dropped = Gate();

        public Task DroppedAsync(CancellationToken ct) => _dropped.Task.WaitAsync(ct);
    }
}