using System.Threading.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;

namespace Tests.Unit.Domain;

internal sealed class FakeChannelConnection : IChannelConnection
{
    private readonly Channel<ChannelMessage> _channel = System.Threading.Channels.Channel.CreateUnbounded<ChannelMessage>();

    public string ChannelId { get; init; } = "test-channel";

    public ChannelHousehold Household { get; init; } = ChannelHousehold.Every;

    public bool AttachOnly { get; init; }

    public bool HostsReviewCopies { get; init; }

    public bool ShowsReasoning { get; init; } = true;

    public bool ShowsToolCalls { get; init; }

    // As a channel endpoint declares it: a channel that shows calls shows their answers unless it says not.
    public bool ShowsToolResults
    {
        get => _showsToolResults ?? ShowsToolCalls;
        init => _showsToolResults = value;
    }

    private readonly bool? _showsToolResults;

    public bool IsConnected { get; init; } = true;

    public IChannelLink? Link { get; init; }

    public string? ConversationIdToReturn { get; init; }

    public Func<Task>? ReplyGate { get; init; }

    // Holds a reply of the test's choosing before the channel takes it: the agent starts a conversation's
    // next turn only once its last reply was answered.
    public Func<SendReplyParams, Task>? HoldReply { get; init; }

    public Action<SendReplyParams>? OnReply { get; init; }

    // What the channel answers each reply with; nothing handed back unless a test says.
    public Func<SendReplyParams, ReplyReceipt>? Receipts { get; init; }

    // A channel that cannot hand out a stream at all: the merge isolates a stream dying mid-flight
    // (ConsumeStream), so only a fault while the pipeline is built reaches the monitor's catch, wrapped.
    public Exception? StreamFailure { get; init; }

    public IAsyncEnumerable<ChannelMessage> Messages =>
        StreamFailure is null ? _channel.Reader.ReadAllAsync() : throw StreamFailure;

    // Written by every conversation group at once, so under a lock and read as a copy (a plain List
    // lost replies under a loaded suite).
    private readonly List<SendReplyParams> _sentReplies = [];

    public IReadOnlyList<SendReplyParams> SentReplies
    {
        get
        {
            lock (_sentReplies)
            {
                return [.. _sentReplies];
            }
        }
    }

    public List<(string AgentId, string TopicName, string Sender, string? InitialPrompt, string? ExistingConversationId)> CreatedConversations { get; } = [];

    public List<Principal?> CreatedFor { get; } = [];

    public List<bool> CreatedAsGroup { get; } = [];

    // The key each was told its turn's replies carry.
    public List<string?> AnnouncedKeys { get; } = [];

    public async Task<ReplyReceipt> SendReplyAsync(SendReplyParams reply, CancellationToken ct)
    {
        if (ReplyGate is not null)
        {
            await ReplyGate();
        }

        if (HoldReply is not null)
        {
            await HoldReply(reply);
        }

        lock (_sentReplies)
        {
            _sentReplies.Add(reply);
        }

        OnReply?.Invoke(reply);
        return Receipts?.Invoke(reply) ?? ReplyReceipt.None;
    }

    // What a person asked here answers: a yes, unless a test has them turn calls down.
    public ToolApprovalResult ApprovalAnswer { get; init; } = ToolApprovalResult.Approved;

    private readonly List<ApprovalAsk> _askedApprovals = [];

    public IReadOnlyList<ApprovalAsk> AskedApprovals
    {
        get
        {
            lock (_askedApprovals)
            {
                return [.. _askedApprovals];
            }
        }
    }

    public Task<ToolApprovalResult?> AskApprovalAsync(ApprovalAsk ask, CancellationToken ct)
    {
        lock (_askedApprovals)
        {
            _askedApprovals.Add(ask);
        }

        return Task.FromResult<ToolApprovalResult?>(ApprovalAnswer);
    }

    public List<ApprovalAsk> OfferedApprovals { get; } = [];

    public Task<ToolApprovalResult?> OfferApprovalAsync(ApprovalAsk ask, CancellationToken ct)
    {
        lock (OfferedApprovals)
        {
            OfferedApprovals.Add(ask);
        }

        return Task.FromResult<ToolApprovalResult?>(null);
    }

    public Task SettleApprovalAsync(string approvalId, ToolApprovalResult result, CancellationToken ct) =>
        Task.CompletedTask;

    // What the page behind this channel's turns answers a call of its own tool with, and every call it was given.
    public Func<CallPageToolParams, string>? Page { get; init; }

    private readonly List<CallPageToolParams> _pageCalls = [];

    public IReadOnlyList<CallPageToolParams> PageCalls
    {
        get
        {
            lock (_pageCalls)
            {
                return [.. _pageCalls];
            }
        }
    }

    public Task<string> CallPageToolAsync(CallPageToolParams call, CancellationToken ct)
    {
        lock (_pageCalls)
        {
            _pageCalls.Add(call);
        }

        return Task.FromResult(Page?.Invoke(call) ?? throw new NotSupportedException("This channel has no page."));
    }

    public Dictionary<string, byte[]> Attachments { get; } = [];

    private readonly List<(string Id, ConversationContext? Turn)> _fetched = [];

    public IReadOnlyList<string> FetchedAttachments
    {
        get
        {
            lock (_fetched)
            {
                return [.. _fetched.Select(f => f.Id)];
            }
        }
    }

    // Each fetch with the turn it was signed for, as the agent's own connection would sign it.
    public IReadOnlyList<(string Id, ConversationContext? Turn)> Fetches
    {
        get
        {
            lock (_fetched)
            {
                return [.. _fetched];
            }
        }
    }

    public Task<byte[]?> FetchAttachmentAsync(string attachmentId, ConversationContext? turn, CancellationToken ct)
    {
        lock (_fetched)
        {
            _fetched.Add((attachmentId, turn));
        }

        return Task.FromResult(Attachments.GetValueOrDefault(attachmentId));
    }

    private readonly List<(string ConversationId, AttachmentReference Attachment, byte[] Bytes)> _stored = [];

    public IReadOnlyList<(string ConversationId, AttachmentReference Attachment, byte[] Bytes)> StoredAttachments
    {
        get
        {
            lock (_stored)
            {
                return [.. _stored];
            }
        }
    }

    // A channel that refuses every copy handed to it.
    public bool KeepsCopies { get; init; } = true;

    public Task<bool> StoreAttachmentAsync(
        string conversationId, AttachmentReference attachment, byte[] bytes, CancellationToken ct)
    {
        if (!KeepsCopies)
        {
            return Task.FromResult(false);
        }

        lock (_stored)
        {
            _stored.Add((conversationId, attachment, bytes));
        }

        return Task.FromResult(true);
    }

    private readonly List<(string ConversationId, AttachmentReference File, byte[] Bytes)> _sentFiles = [];

    public IReadOnlyList<(string ConversationId, AttachmentReference File, byte[] Bytes)> SentFiles
    {
        get
        {
            lock (_sentFiles)
            {
                return [.. _sentFiles];
            }
        }
    }

    public Task<bool> SendFileAsync(string conversationId, AttachmentReference file, byte[] bytes, CancellationToken ct)
    {
        lock (_sentFiles)
        {
            _sentFiles.Add((conversationId, file, bytes));
        }

        return Task.FromResult(true);
    }

    // What is run as the agent says a stop is settled, with the conversation it was in.
    public Action<string, string?>? OnStopSettled { get; set; }

    public Task SettleStopAsync(string conversationId, string? agentId, CancellationToken ct)
    {
        OnStopSettled?.Invoke(conversationId, agentId);
        return Task.CompletedTask;
    }

    public Task<string?> CreateConversationAsync(string agentId, string topicName, string sender, string? initialPrompt, string? address, string? existingConversationId, Principal? principal, bool group, string? turnKey, CancellationToken ct)
    {
        CreatedConversations.Add((agentId, topicName, sender, initialPrompt, existingConversationId));
        CreatedFor.Add(principal);
        CreatedAsGroup.Add(group);
        AnnouncedKeys.Add(turnKey);
        return Task.FromResult(ConversationIdToReturn);
    }

    // As a channel server sends a person's message: signed with the accounts test key for this channel
    // as the principal's account, or the household's guest for one naming none, so the agent admits it.
    // A message already carrying an assertion keeps it; a fire carries none.
    public void WriteMessage(ChannelMessage message) => _channel.Writer.TryWrite(AsSent(message));

    // A person's message with no assertion at all: what a misbehaving channel server would send.
    public void WriteUnsigned(ChannelMessage message) => _channel.Writer.TryWrite(message);

    public ChannelMessage AsSent(ChannelMessage message) =>
        message.Origin is not null || message.Assertion is not null
            ? message
            : message with
            {
                Assertion = message.Principal?.Account is { } account
                    ? TestAssertions.Of(account, ChannelId)
                    : TestAssertions.OfGuest(MonitorTestMocks.GuestHousehold, ChannelId)
            };

    public void Complete() => _channel.Writer.TryComplete();

}