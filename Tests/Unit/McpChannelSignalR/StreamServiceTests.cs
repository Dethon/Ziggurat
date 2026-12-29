using System.Threading.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

public class StreamServiceTests : IDisposable
{
    private readonly SessionService _sessionService = new();
    private readonly Mock<IPushNotificationService> _pushNotification = new();
    private readonly Mock<IThreadStateStore> _threadStore = new();
    private readonly Mock<ILogger<StreamService>> _logger = new();
    private readonly StreamService _sut;

    public StreamServiceTests()
    {
        _sut = new StreamService(
            _sessionService,
            _threadStore.Object,
            _pushNotification.Object,
            TimeProvider.System,
            _logger.Object);
    }

    [Fact]
    public void GetOrCreateStream_CreatesAndReusesStream()
    {
        var channel1 = _sut.GetOrCreateStream("topic1", "prompt", "user1");
        channel1.ShouldNotBeNull();
        _sut.IsStreaming("topic1").ShouldBeTrue();

        var channel2 = _sut.GetOrCreateStream("topic1", "p2", "u1");
        channel1.ShouldBeSameAs(channel2);
    }

    // For a page between a stream's state and its wire, not a second history: a minute, and gone with its topic.
    [Theory]
    [InlineData(59, false, true)]
    [InlineData(61, false, false)]
    [InlineData(1, true, false)]
    public async Task AStreamJustOver_IsKeptForAPageStillJoiningIt_AndNoLonger(int secondsAfter, bool deleted, bool kept)
    {
        var clock = new FakeTimeProvider();
        using var streams = new StreamService(
            _sessionService, _threadStore.Object, _pushNotification.Object, clock, _logger.Object);
        streams.GetOrCreateStream("topic1", "prompt", "user1");
        var seen = StreamSeen.Of(streams.GetStreamState("topic1")!);
        await streams.WriteMessageAsync("topic1", new ChatStreamMessage { Content = "the end", MessageId = "m-1" });

        streams.CancelStream("topic1");
        if (deleted)
        {
            streams.Forget("topic1");
        }

        clock.Advance(TimeSpan.FromSeconds(secondsAfter));

        streams.RestOf("topic1", seen).Select(m => m.Content).ShouldBe(kept ? ["the end"] : []);
    }

    // A tool call and its answer reach the page as steps of the message they were sent under.
    [Theory]
    [InlineData(ReplyContentType.ToolCall)]
    [InlineData(ReplyContentType.ToolResult)]
    public async Task WriteReplyAsync_AToolStep_IsWrittenAsThatStep(ReplyContentType kind)
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        var channel = _sut.GetOrCreateStream("topic1", "prompt", "user1");
        var reader = channel.Subscribe();
        var step = new ToolCallStep { CallId = "c1", Name = "mcp__x__glob", Arguments = "{}" };

        await _sut.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "100:200", ContentType = kind, IsComplete = false, MessageId = "msg-1",
            Content = System.Text.Json.JsonSerializer.Serialize(step, ChannelProtocol.SerializerOptions)
        });

        var msg = await reader.ReadAsync();
        msg.Tools.ShouldBe([step]);
        (msg.MessageId, msg.Content).ShouldBe(("msg-1", null));
    }

    // ADR-0035: a turn that finds no live session delivers by persistence alone. The miss is
    // the designed offline path, so it returns early and stays quiet — debug, never a warning
    // per chunk.
    [Fact]
    public async Task WriteReplyAsync_NoLiveSession_ReturnsEarlyAndLogsDebugNotWarning()
    {
        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "hello", ContentType = ReplyContentType.Text, IsComplete = false });

        _logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
        _logger.Verify(l => l.Log(
            LogLevel.Debug,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    // The coercion this replaces keyed stream state under the conversation spelling, a key no
    // topic lookup could ever answer. The miss must leave nothing behind.
    [Fact]
    public async Task WriteReplyAsync_NoLiveSession_LeavesNoStreamStateBehind()
    {
        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "hello", ContentType = ReplyContentType.Text, IsComplete = false });

        _sut.GetStreamState("100:200").ShouldBeNull();
        _sut.IsStreaming("100:200").ShouldBeFalse();
    }

    [Fact]
    public async Task WriteReplyAsync_StreamComplete_CompletesStream()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _sut.GetOrCreateStream("topic1", "prompt", "user1");

        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true });

        _sut.IsStreaming("topic1").ShouldBeFalse();
    }

    [Fact]
    public async Task CancelStream_EndsItsReadersAndCleansUp()
    {
        _sut.GetOrCreateStream("topic1", "prompt", "user1");
        var reader = _sut.Join("topic1")!.Value.Live;

        _sut.CancelStream("topic1");

        (await reader.WaitToReadAsync()).ShouldBeFalse();
        _sut.IsStreaming("topic1").ShouldBeFalse();
    }

    [Fact]
    public void Hold_IsOfAStreamThatRuns()
    {
        _sut.Hold("nonexistent").ShouldBeNull();

        _sut.GetOrCreateStream("topic1", "prompt", "user1");
        _sut.Hold("topic1").ShouldNotBeNull();
    }

    // A stop comes while the agent is still writing. A piece written as the stream ended brought its buffer
    // back with no stream to it, and a page opening the topic drew a reply in flight that nothing would end.
    // The window is a few instructions wide, so it is tried many times, each on a topic of its own; a service keeps a
    // stream a minute past its end and looks over all it keeps at each, so none is given many.
    [Fact]
    public async Task AStreamStoppedWhileItIsWrittenTo_LeavesNothingBehind()
    {
        const int tries = 20_000;
        var written = 0;
        List<string> left = [];
        foreach (var topics in Enumerable.Range(0, tries).Select(i => $"topic-{i}").Chunk(50))
        {
            using var streams = new StreamService(
                _sessionService, _threadStore.Object, _pushNotification.Object, TimeProvider.System, _logger.Object);
            var opened = Channel.CreateUnbounded<string>();
            var writer = Task.Run(async () =>
            {
                await foreach (var topic in opened.Reader.ReadAllAsync())
                {
                    while (streams.IsStreaming(topic))
                    {
                        await streams.WriteMessageAsync(topic, new ChatStreamMessage { Content = "a", MessageId = "m1" });
                        written++;
                    }
                }
            });

            foreach (var topic in topics)
            {
                streams.GetOrCreateStream(topic, "prompt", "user1");
                opened.Writer.TryWrite(topic);
                SpinWait.SpinUntil(() => streams.GetStreamState(topic)!.BufferedMessages.Count > 0);
                streams.CancelStream(topic);
            }

            opened.Writer.Complete();
            await writer;
            left.AddRange(topics.Where(topic => streams.GetStreamState(topic) is not null));
        }

        written.ShouldBeGreaterThan(tries);
        left.ShouldBeEmpty();
    }

    [Fact]
    public void GetStreamState_ActiveStream_ReturnsState()
    {
        _sut.GetOrCreateStream("topic1", "my prompt", "user1");

        var state = _sut.GetStreamState("topic1");
        state.ShouldNotBeNull();
        state.IsProcessing.ShouldBeTrue();
        state.CurrentPrompt.ShouldBe("my prompt");
    }

    // A finished reply is news for whoever may see the topic, and its name with it: a private
    // topic's reaches its owner's devices and nobody else's in the space.
    [Fact]
    public async Task WriteReplyAsync_StreamCompleteOnAPrivateTopic_PushesToItsOwnerAlone()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: "myspace", topicName: "Apartment search");
        _threadStore.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("agent1", 100, 200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TopicMetadata("topic1", 100, 200, "agent1", "Apartment search", DateTimeOffset.UtcNow, null,
                SpaceSlug: "myspace", OwnerId: "fran", TenantId: "home"));
        _sut.GetOrCreateStream("topic1", "prompt", "fran");

        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true });

        await Eventually.Until(() => _pushNotification.Invocations.Count > 0, "the push to go out");
        _pushNotification.Verify(p => p.SendToPersonAsync(
            new Account("home", "fran"), "myspace",
            new PushNotice("Apartment search", "The agent has finished responding", "/myspace", new PushTopic("agent1", "topic1"), Reply: true),
            It.IsAny<CancellationToken>()), Times.Once);
        _pushNotification.Verify(p => p.SendToSpaceAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PushNotice>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // A side chat is in no list, so a tap opens it in the conversation it was opened beside: named apart, for a phone's
    // worker from before knows a push by one conversation, and opens that.
    [Fact]
    public async Task WriteReplyAsync_StreamCompleteInASideChat_PushesTheMainChatAndTheSideChatInIt()
    {
        _sessionService.StartSession("side1", "agent1", 100, 200, spaceSlug: "myspace", topicName: "And parking?");
        _threadStore.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("agent1", 100, 200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TopicMetadata("side1", 100, 200, "agent1", "And parking?", DateTimeOffset.UtcNow, null,
                SpaceSlug: "myspace", OwnerId: "fran", TenantId: "home", SideOf: new SideChatOf("topic1", "1:2")));
        _sut.GetOrCreateStream("side1", "prompt", "fran");

        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true });

        await Eventually.Until(() => _pushNotification.Invocations.Count > 0, "the push to go out");
        _pushNotification.Verify(p => p.SendToPersonAsync(
            new Account("home", "fran"), "myspace",
            new PushNotice("And parking?", "The agent has finished responding", "/myspace",
                new PushTopic("agent1", "topic1", SideTopicId: "side1"), Reply: true),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A space is its household's, so a conversation no topic of a household holds has no space whose
    // phones may hear of it.
    [Fact]
    public async Task WriteReplyAsync_StreamCompleteOnAConversationNoHouseholdHolds_PushesToNobody()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: "myspace", topicName: "Apartment search");
        _sut.GetOrCreateStream("topic1", "prompt", "user1");

        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true });

        await Eventually.Settle();
        _pushNotification.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WriteReplyAsync_StreamComplete_FallsBackToDefaultTitleWhenNoTopicName()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: "myspace");
        HoldsASharedTopic();
        _sut.GetOrCreateStream("topic1", "prompt", "user1");

        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true });

        // Allow fire-and-forget to complete
        await Task.Delay(100);

        _pushNotification.Verify(p => p.SendToSpaceAsync(
            "home",
            "myspace",
            new PushNotice("New response", "The agent has finished responding", "/myspace", new PushTopic("agent1", "topic1"), Reply: true),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A finished reply's push says what the reply said — its last text, not the reasoning or the
    // tool calls on the way — and names the conversation, so a tap opens it.
    [Fact]
    public async Task WriteReplyAsync_StreamComplete_PushesWhatTheReplySaid()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: "myspace", topicName: "Apartment search");
        HoldsASharedTopic();
        _sut.GetOrCreateStream("topic1", "prompt", "user1");

        await Reply("Let me look.", "msg-1");
        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "searching listings", ContentType = ReplyContentType.Reasoning, IsComplete = false, MessageId = "msg-2" });
        await Reply("**Two flats** fit", "msg-2");
        await Reply(" your budget.", "msg-2");
        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true });

        await Eventually.Until(() => _pushNotification.Invocations.Count > 0, "the push to go out");
        _pushNotification.Verify(p => p.SendToSpaceAsync(
            "home", "myspace",
            new PushNotice("Apartment search", "Two flats fit your budget.", "/myspace", new PushTopic("agent1", "topic1"), Reply: true),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A phone shows a line or two; the rest is a tap away.
    [Fact]
    public async Task WriteReplyAsync_StreamCompleteOnALongReply_PushesItsOpening()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: "myspace", topicName: "Apartment search");
        HoldsASharedTopic();
        _sut.GetOrCreateStream("topic1", "prompt", "user1");

        await Reply(string.Join(' ', Enumerable.Repeat("flat", 100)), "msg-1");
        await _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true });

        await Eventually.Until(() => _pushNotification.Invocations.Count > 0, "the push to go out");
        var notice = _pushNotification.Invocations.Single().Arguments[2].ShouldBeOfType<PushNotice>();
        notice.Body.ShouldEndWith("flat…");
        notice.Body.Length.ShouldBeLessThanOrEqualTo(StreamService.PushExcerptLength + 1);
    }

    private Task Reply(string text, string messageId) =>
        _sut.WriteReplyAsync(new SendReplyParams
        { ConversationId = "100:200", Content = text, ContentType = ReplyContentType.Text, IsComplete = false, MessageId = messageId });

    private void HoldsASharedTopic() =>
        _threadStore.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("agent1", 100, 200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TopicMetadata("topic1", 100, 200, "agent1", "Apartment search", DateTimeOffset.UtcNow, null,
                SpaceSlug: "myspace", OwnerId: "fran", TenantId: "home", Shared: true));

    [Fact]
    public async Task WriteReplyAsync_FirstAgentCompletes_StreamStaysAliveForSecondAgent()
    {
        // Arrange: simulate two messages on the same topic (message1 then enqueued message2)
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        var channel = _sut.GetOrCreateStream("topic1", "prompt1", "user1");
        _sut.Hold("topic1"); // message 1
        _sut.Hold("topic1"); // message 2 (enqueued)

        var reader = channel.Subscribe();

        // Act: first agent completes its response
        await _sut.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "100:200", Content = "done with download 1",
            ContentType = ReplyContentType.Text, IsComplete = true, MessageId = "msg-1"
        });

        // Assert: stream should still be alive for second agent
        _sut.IsStreaming("topic1").ShouldBeTrue();

        await _sut.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "100:200", Content = "starting download 2",
            ContentType = ReplyContentType.Text, IsComplete = false, MessageId = "msg-2"
        });

        var msg1 = await reader.ReadAsync();
        msg1.Content.ShouldBe("done with download 1");

        var complete1 = await reader.ReadAsync();
        complete1.IsComplete.ShouldBeTrue();

        var msg2 = await reader.ReadAsync();
        msg2.Content.ShouldBe("starting download 2");
    }

    [Fact]
    public async Task WriteReplyAsync_LastAgentCompletes_StreamTornDown()
    {
        // Arrange: two pending messages
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _sut.GetOrCreateStream("topic1", "prompt1", "user1");
        _sut.Hold("topic1"); // message 1
        _sut.Hold("topic1"); // message 2

        // Act: both agents complete
        await _sut.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "100:200", Content = "", ContentType = ReplyContentType.StreamComplete,
            IsComplete = true, MessageId = "msg-1"
        });
        await _sut.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "100:200", Content = "", ContentType = ReplyContentType.StreamComplete,
            IsComplete = true, MessageId = "msg-2"
        });

        // Assert: stream should be torn down after last agent completes
        _sut.IsStreaming("topic1").ShouldBeFalse();
    }

    public void Dispose() => _sut.Dispose();
}