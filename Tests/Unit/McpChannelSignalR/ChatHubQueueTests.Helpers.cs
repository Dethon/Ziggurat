using Domain.Agents;
using Domain.Channels;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Security;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.McpTools;
using McpChannelSignalR.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

public sealed partial class ChatHubQueueTests
{
    // A turn's stream end under its key, as the agent's send_reply reaches the hub through the tool itself.
    private async Task<ReplyReceipt> EndTurnThroughTheToolAsync(string turnKey) =>
        ReplyReceipt.Parse(await SendReplyTool.McpRun(
            ConversationId, "", ReplyContentType.StreamComplete, true, messageId: null,
            new ServiceCollection().AddSingleton<IStreamService>(_streamService).BuildServiceProvider(), turnKey));

    // What create_conversation reads off the server's services, over this hub's own.
    private ServiceProvider ToolServices() =>
        new ServiceCollection()
            .AddSingleton(_sessionService)
            .AddSingleton(_streamService)
            .AddSingleton(_store.Object)
            .AddSingleton(_sender.Object)
            .BuildServiceProvider();

    private static string IdOf(QueueChangedNotification queue, string content) =>
        queue.Items.Single(i => i.Content == content).Id;

    // The key the agent answers a message's turn under: the one the channel sent it with, else one of its own.
    private string TurnKeyOf(string content)
    {
        lock (_receivedLock)
        {
            return _received.Single(m => m.Content == content).TurnKey ?? TurnKey.Mint();
        }
    }

    private IReadOnlyList<string> SentAsSteers()
    {
        lock (_receivedLock)
        {
            return [.. _received.Where(m => m.Steer).Select(m => m.Content)];
        }
    }

    private Task<AttachmentReference> UploadAsync(bool elsewhere = false) =>
        _attachmentStore.SaveAsync(
            new AgentKey(elsewhere ? "8:99" : ConversationId, "jack"), "default", "photo.png", "image/png",
            new MemoryStream([1, 2, 3]), CancellationToken.None);

    private static readonly AttachmentReference _photo = new()
    {
        Id = "7-42/abc",
        FileName = "photo.png",
        MediaType = "image/png",
        SizeBytes = 4
    };

    private void NoTopicIsKept() =>
        _store.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("jack", 7, 42)).ReturnsAsync((TopicMetadata?)null);

    private void GivenTheTopic(string? owner, bool shared) =>
        _store.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("jack", 7, 42)).ReturnsAsync(TopicOf(owner, shared));

    private static TopicMetadata TopicOf(string? owner, bool shared) =>
        new(TopicId, 7, 42, "jack", "Chat", DateTimeOffset.UtcNow, null, OwnerId: owner, TenantId: "home", Shared: shared);

    private List<(string Group, QueueChangedNotification Notification)> TellsOfTheQueue()
    {
        var told = new List<(string, QueueChangedNotification)>();
        _sender.Setup(s => s.SendToGroupAsync(
                It.IsAny<string>(), "OnQueueChanged", It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback((string group, string _, object notification, CancellationToken _) =>
            {
                lock (told)
                {
                    told.Add((group, (QueueChangedNotification)notification));
                }
            })
            .Returns(Task.CompletedTask);
        return told;
    }

    // The next push of the queue waits for the test to answer it; the ones after it go through.
    private HeldAnswer HoldTheNextQueuePush()
    {
        var held = new HeldAnswer();
        var first = 0;
        _sender.Setup(s => s.SendToGroupAsync(
                It.IsAny<string>(), "OnQueueChanged", It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns(() => Interlocked.Exchange(ref first, 1) == 0 ? held.WaitAsync() : Task.CompletedTask);
        return held;
    }

    private List<(string Group, QueueReturnedNotification Notification)> TellsOfReturns()
    {
        var told = new List<(string, QueueReturnedNotification)>();
        _sender.Setup(s => s.SendToGroupAsync(
                It.IsAny<string>(), "OnQueueReturned", It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback((string group, string _, object notification, CancellationToken _) =>
            {
                lock (told)
                {
                    told.Add((group, (QueueReturnedNotification)notification));
                }
            })
            .Returns(Task.CompletedTask);
        return told;
    }

    // A return's telling, as one line: whose pages, which topic and space, and which sends it names.
    private static string Told((string Group, QueueReturnedNotification Notification) told) =>
        $"{told.Group} {told.Notification.TopicId} {told.Notification.SpaceSlug} {string.Join(",", told.Notification.CorrelationIds ?? [])}";

    private static List<T> Snapshot<T>(List<T> told)
    {
        lock (told)
        {
            return [.. told];
        }
    }

    private static QueueChangedNotification Latest(List<(string Group, QueueChangedNotification Notification)> told)
    {
        lock (told)
        {
            return told.Select(t => t.Notification).MaxBy(n => n.Revision)!;
        }
    }

    private static IReadOnlyList<string> GroupsToldLast(List<(string Group, QueueChangedNotification Notification)> told)
    {
        var latest = Latest(told).Revision;
        lock (told)
        {
            return [.. told.Where(t => t.Notification.Revision == latest).Select(t => t.Group).Order()];
        }
    }

    private static SignedInCaller CallerAs(string userId, string sessionId) =>
        Caller(new ForwardedAccount(userId, "home", ["member"], SessionId: sessionId));

    private static SignedInCaller Caller(ForwardedAccount account)
    {
        var caller = new SignedInCaller();
        caller.Items[ChatHub.AccountItem] = account;
        return caller;
    }

    private IReadOnlyList<string> Sent()
    {
        lock (_receivedLock)
        {
            return [.. _received.Select(m => m.Content)];
        }
    }

    // Everything the agent was sent until now, the inbox drained first.
    private async Task<IReadOnlyList<string>> SentSoFarAsync()
    {
        await DrainInboxAsync();
        return Sent();
    }

    // What reached the agent, in the order it arrived: each message's words, and "cancel" for a stop's.
    private async Task<IReadOnlyList<string>> ArrivedSoFarAsync()
    {
        await DrainInboxAsync();
        lock (_receivedLock)
        {
            return [.. _arrived];
        }
    }

    private async Task AgentWasSentAsync(string content) =>
        await Eventually.Until(async () =>
        {
            await DrainInboxAsync();
            lock (_receivedLock)
            {
                return _received.Any(m => m.Content == content);
            }
        }, $"the agent is sent \"{content}\"");

    private async Task DrainInboxAsync()
    {
        var items = await PollAsync();
        lock (_receivedLock)
        {
            _received.AddRange(items.Select(i => i.Message).OfType<ChannelMessageNotification>());
            _cancels.AddRange(items.Select(i => i.Cancel).OfType<ChannelCancelNotification>());
            _arrived.AddRange(items.Select(i => i.Message?.Content ?? (i.Cancel is not null ? "cancel" : i.Kind.ToString())));
        }
    }

    // The agent polling: its process's name, and the last batch it was handed.
    private PollerCursor _agent = new("agent-1", 0);

    private async Task<IReadOnlyList<ChannelInboxItem>> PollAsync()
    {
        var (items, batch) = await _inbox.ReceiveAsync(
            Subscriber, TimeSpan.Zero, (items, batch) => (items, batch), CancellationToken.None, _agent);
        _agent = _agent with { Received = batch ?? _agent.Received };
        return items;
    }

    // As send_reply finishes a turn: its last words, marked complete.
    private Task FinishTurnAsync(string answer, string? turnKey = null) =>
        _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = ConversationId,
            Content = answer,
            ContentType = ReplyContentType.Text,
            IsComplete = true,
            MessageId = answer,
            TurnKey = turnKey
        });

    // As send_reply streams a turn's words, the turn not over yet.
    private Task StreamAsync(string words, string? turnKey = null, bool? agentInitiated = null, string? messageId = null) =>
        _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = ConversationId,
            Content = words,
            ContentType = ReplyContentType.Text,
            IsComplete = false,
            MessageId = messageId ?? words,
            TurnKey = turnKey,
            AgentInitiated = agentInitiated
        });

    // As the agent ends a turn it refused or that failed: the error, then the stream's end, one turn.
    private async Task RefuseTurnAsync(string error, string? turnKey = null)
    {
        await RefuseWithErrorAsync(error, turnKey);
        await EndRefusedTurnAsync(turnKey);
    }

    private Task RefuseWithErrorAsync(string error, string? turnKey = null) =>
        _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = ConversationId, Content = error, ContentType = ReplyContentType.Error, IsComplete = false,
            TurnKey = turnKey
        });

    private Task EndRefusedTurnAsync(string? turnKey = null) =>
        _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = ConversationId, Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true,
            TurnKey = turnKey
        });

    private static Wire Read(IAsyncEnumerable<ChatStreamMessage> chunks) => new(chunks);
}