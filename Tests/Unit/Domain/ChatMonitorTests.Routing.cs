using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Monitor;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain;

public partial class ChatMonitorTests
{
    [Fact]
    public async Task Monitor_SecondMessageFromDifferentChannelInSameConversation_RepliesToThatChannel()
    {
        // A voice-started conversation is mirrored into WebChat under the same ConversationId, so the
        // WebChat message joins the voice group; its reply must still go to WebChat alone, or WebChat
        // stays "streaming" without its StreamComplete.
        var threadResolver = MonitorTestMocks.CreateThreadResolver();

        var completes = 0;
        var firstSpoken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void track(SendReplyParams r)
        {
            if (r.ContentType != ReplyContentType.StreamComplete)
            {
                return;
            }

            var n = Interlocked.Increment(ref completes);
            if (n == 1)
            {
                firstSpoken.TrySetResult();
            }
            else if (n == 2)
            {
                secondDelivered.TrySetResult();
            }
        }

        var voice = new FakeChannelConnection { ChannelId = "voice", OnReply = track };
        var webchat = new FakeChannelConnection { ChannelId = "webchat", OnReply = track };
        var fakeAgent = MonitorTestMocks.CreateAgent();
        var agentFactory = MonitorTestMocks.CreateAgentFactory(fakeAgent);

        var monitor = new ChatMonitor(
            [voice, webchat],
            agentFactory,
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            new Mock<ILogger<ChatMonitor>>().Object,
            TestAssertions.Verifier());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = monitor.Monitor(cts.Token);

        voice.WriteMessage(MonitorTestMocks.CreateChannelMessage(
            conversationId: "7:42", channelId: "voice", agentId: "jonas"));
        await firstSpoken.Task.WaitAsync(cts.Token);

        webchat.WriteMessage(MonitorTestMocks.CreateChannelMessage(
            conversationId: "7:42", channelId: "webchat", agentId: "jonas"));
        await secondDelivered.Task.WaitAsync(cts.Token);

        voice.Complete();
        webchat.Complete();
        await run;

        // One completion per channel proves both the routing and that nothing fanned out twice.
        voice.SentReplies.Count(r => r.ContentType == ReplyContentType.StreamComplete && r.IsComplete).ShouldBe(1);
        webchat.SentReplies.Count(r => r.ContentType == ReplyContentType.StreamComplete && r.IsComplete).ShouldBe(1);
    }

    [Fact]
    public async Task Monitor_DownloadOriginIntoExistingConversation_AnnouncesTurnStartBeforeFirstReply()
    {
        // The announce (create_conversation with the existing id, the alert as initialPrompt) must
        // precede the first chunk, so the channel's stream exists when chunks arrive.
        var threadResolver = MonitorTestMocks.CreateThreadResolver();
        FakeChannelConnection? signalrRef = null;
        bool? announcedAtFirstReply = null;
        var signalr = new FakeChannelConnection
        {
            ChannelId = "signalr",
            OnReply = _ => announcedAtFirstReply ??= signalrRef!.CreatedConversations.Count == 1
        };
        signalrRef = signalr;
        signalr.Complete();
        var library = MonitorTestMocks.CreateChannel("library", new ChannelMessage
        {
            ConversationId = "7:42",
            Content = "[download-complete] film.mkv",
            Sender = "fran",
            ChannelId = "library",
            AgentId = "jack",
            Origin = new MessageOrigin(MessageOriginKind.Download, null),
            ReplyTo = [new ReplyTarget("signalr", "7:42")]
        });
        var fakeAgent = MonitorTestMocks.CreateAgent();

        var monitor = new ChatMonitor(
            [library, signalr],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        var announce = signalr.CreatedConversations.ShouldHaveSingleItem();
        announce.ExistingConversationId.ShouldBe("7:42");
        announce.InitialPrompt.ShouldBe("[download-complete] film.mkv");
        announce.Sender.ShouldBe("fran");
        announcedAtFirstReply.ShouldNotBeNull();
        announcedAtFirstReply.ShouldBe(true);
        signalr.SentReplies.ShouldContain(r => r.ContentType == ReplyContentType.StreamComplete && r.IsComplete);
    }

    [Fact]
    public async Task Monitor_UserMessageWithoutOrigin_DoesNotAnnounce()
    {
        var threadResolver = MonitorTestMocks.CreateThreadResolver();
        var message = MonitorTestMocks.CreateChannelMessage();
        var channel = MonitorTestMocks.CreateChannel(messages: message);
        var fakeAgent = MonitorTestMocks.CreateAgent();

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        channel.CreatedConversations.ShouldBeEmpty();
        channel.SentReplies.ShouldContain(r => r.ContentType == ReplyContentType.StreamComplete);
    }

    [Fact]
    public async Task Monitor_ScheduleOriginMintingConversation_DoesNotAnnounceMintedTarget()
    {
        // The opening message's create_conversation already set up the stream; an announce on top
        // would double-count its pending replies and wedge it open.
        var threadResolver = MonitorTestMocks.CreateThreadResolver();
        var signalr = new FakeChannelConnection { ChannelId = "signalr", ConversationIdToReturn = "minted-signalr" };
        signalr.Complete();
        var scheduling = MonitorTestMocks.CreateChannel("scheduling", new ChannelMessage
        {
            ConversationId = "fire-1",
            Content = "Check stalled torrents",
            Sender = "scheduler",
            ChannelId = "scheduling",
            AgentId = "jonas",
            Origin = new MessageOrigin(MessageOriginKind.Schedule, "sched-1"),
            ReplyTo = [new ReplyTarget("signalr", null)]
        });
        var fakeAgent = MonitorTestMocks.CreateAgent();

        var monitor = new ChatMonitor(
            [scheduling, signalr],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        var mint = signalr.CreatedConversations.ShouldHaveSingleItem();
        mint.ExistingConversationId.ShouldBeNull();
        signalr.SentReplies.ShouldContain(r => r.ContentType == ReplyContentType.StreamComplete && r.IsComplete);
    }
}