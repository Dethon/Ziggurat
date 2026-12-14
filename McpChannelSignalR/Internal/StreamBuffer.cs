using System.Text;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Internal;

// What a topic's stream has written, for a page that joins it or comes back to it mid-reply: the running
// turn whole, and the two before it. A turn is let go only once the history holds it, which the buffer
// is not told: a steer is written the moment the reply it cut ends, before that reply is kept, and a turn
// a service started beside a person's (a fire) starts while theirs still runs, so two stay. Never a count of the latest messages: a turn's calls are
// answered under one id written near its start, and a page shown a long reply's tail alone drew it
// without its start and every earlier call as still running.
internal sealed class StreamBuffer
{
    private readonly List<ChatStreamMessage> _messages = [];
    private readonly Dictionary<string, int> _messageIndexByMessageId = new();
    private readonly Dictionary<string, StringBuilder> _contentByMessageId = new();
    private readonly Dictionary<string, StringBuilder> _reasoningByMessageId = new();
    private readonly Dictionary<string, IReadOnlyList<ToolCallStep>> _toolsByMessageId = new();
    private readonly Lock _lock = new();

    // The last resort for a turn that never ends, far past any reply a person waits for. A page coming
    // back names every message it was handed (StreamSeen), so the hub must take a message that long
    // (ConfigModule.MaxReceiveBytes).
    internal const int Ceiling = 2000;

    private const int EndedTurnsKept = 2;

    public void Add(ChatStreamMessage message)
    {
        lock (_lock)
        {
            if (message.UserMessage is not null && _messages is [.., { UserMessage: null }])
            {
                LetGoOfTurnsLongEnded();
            }

            if (message.UserMessage is not null ||
                message.ApprovalRequest is not null ||
                message.IsComplete ||
                message.Error is not null)
            {
                AddNewMessage(message);
                return;
            }

            if (message.MessageId is null)
            {
                AddNewMessage(message);
                return;
            }

            if (_messageIndexByMessageId.TryGetValue(message.MessageId, out var index))
            {
                AppendToMessage(message, index);
            }
            else
            {
                AddNewMessage(message);
                _messageIndexByMessageId[message.MessageId] = _messages.Count - 1;

                if (message.Content is not null)
                {
                    _contentByMessageId[message.MessageId] = new StringBuilder(message.Content);
                }

                if (message.Reasoning is not null)
                {
                    _reasoningByMessageId[message.MessageId] = new StringBuilder(message.Reasoning);
                }

                if (message.Tools is not null)
                {
                    _toolsByMessageId[message.MessageId] = message.Tools;
                }
            }
        }
    }

    private void AddNewMessage(ChatStreamMessage message)
    {
        if (_messages.Count >= Ceiling)
        {
            RemoveOldestMessage();
        }

        _messages.Add(message);
    }

    // A turn starts at a person's message that follows something said: several people's messages, or steers
    // drawn together, start one turn.
    private void LetGoOfTurnsLongEnded()
    {
        var oldestKept = Enumerable.Range(0, _messages.Count)
            .Where(i => _messages[i].UserMessage is not null && (i == 0 || _messages[i - 1].UserMessage is null))
            .TakeLast(EndedTurnsKept)
            .FirstOrDefault();
        Enumerable.Range(0, oldestKept).ToList().ForEach(_ => RemoveOldestMessage());
    }

    private void RemoveOldestMessage()
    {
        var oldest = _messages[0];
        _messages.RemoveAt(0);

        if (oldest.MessageId is not null && _messageIndexByMessageId.ContainsKey(oldest.MessageId))
        {
            _messageIndexByMessageId.Remove(oldest.MessageId);
            _contentByMessageId.Remove(oldest.MessageId);
            _reasoningByMessageId.Remove(oldest.MessageId);
            _toolsByMessageId.Remove(oldest.MessageId);
        }

        foreach (var key in _messageIndexByMessageId.Keys.ToList())
        {
            _messageIndexByMessageId[key]--;
        }
    }

    private void AppendToMessage(ChatStreamMessage chunk, int index)
    {
        var messageId = chunk.MessageId!;

        if (chunk.Content is not null)
        {
            if (!_contentByMessageId.TryGetValue(messageId, out var sb))
            {
                sb = new StringBuilder();
                _contentByMessageId[messageId] = sb;
            }

            sb.Append(chunk.Content);
        }

        if (chunk.Reasoning is not null)
        {
            if (!_reasoningByMessageId.TryGetValue(messageId, out var sb))
            {
                sb = new StringBuilder();
                _reasoningByMessageId[messageId] = sb;
            }

            sb.Append(chunk.Reasoning);
        }

        // A call's answer comes after the call, under the call's id, and folds into it.
        if (chunk.Tools is not null)
        {
            _toolsByMessageId[messageId] = ToolCallStep.Upsert(_toolsByMessageId.GetValueOrDefault(messageId), chunk.Tools);
        }

        _messages[index] = _messages[index] with
        {
            Content = _contentByMessageId.GetValueOrDefault(messageId)?.ToString(),
            Reasoning = _reasoningByMessageId.GetValueOrDefault(messageId)?.ToString(),
            Tools = _toolsByMessageId.GetValueOrDefault(messageId),
            SequenceNumber = chunk.SequenceNumber
        };
    }

    // The id of the message a page following the stream is writing: a person's message and an approval
    // carry none and leave it as it was.
    public string? LastMessageId
    {
        get
        {
            lock (_lock)
            {
                return _messages.LastOrDefault(m => m.MessageId is not null)?.MessageId;
            }
        }
    }

    public IReadOnlyList<ChatStreamMessage> GetAll()
    {
        lock (_lock)
        {
            return [.. _messages];
        }
    }
}