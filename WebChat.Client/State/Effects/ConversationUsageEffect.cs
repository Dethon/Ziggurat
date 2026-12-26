using System.Reactive.Disposables;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Usage;

namespace WebChat.Client.State.Effects;

// What the conversation on screen has cost and reads as, asked of the hub whenever it may have changed:
// as the conversation is opened or the page comes back live on it, as its reply ends, and each time a
// call of the reply being read answers, its workers' calls among them. The agent counts a round before
// it runs the round's calls, so a call's answer is the first a page hears of a round being over, and a
// long turn's conversation is seen to grow while it works rather than all at once at the end.
//
// One question a conversation at a time: answers on their way together are not promised to land in the
// order they were asked, so what asks meanwhile is answered by one more question after it.
public sealed class ConversationUsageEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topics;
    private readonly MessagesStore _messages;
    private readonly ITopicService _topicService;
    private readonly ILogger<ConversationUsageEffect> _logger;
    private readonly IDisposable _registrations;

    // Handlers run wherever an action was dispatched from, a stream's reader among them.
    private readonly Lock _gate = new();

    // Each conversation being asked about, and whether it was asked about again since.
    private readonly Dictionary<string, bool> _asking = [];

    // How many calls each message of a running reply had answered when it was last looked at, by topic.
    private readonly Dictionary<string, Dictionary<string, int>> _answered = [];

    public ConversationUsageEffect(
        Dispatcher dispatcher, TopicsStore topics, MessagesStore messages, ConnectionStore connection,
        ITopicService topicService, ILogger<ConversationUsageEffect> logger)
    {
        _dispatcher = dispatcher;
        _topics = topics;
        _messages = messages;
        _topicService = topicService;
        _logger = logger;
        _registrations = new CompositeDisposable(
            ShownTopicCatchUp.Subscribe(dispatcher, topics, connection, (topicId, moment) => Read(topicId, moment)),
            // A turn's answers all come under one message. The first is written on the live buffer; by the
            // second round that message has its bubble, and the rest are written there.
            dispatcher.RegisterHandler<StreamChunk>(chunk =>
                ReadIfAnsweredMore(chunk.TopicId, chunk.MessageId, chunk.Tools, nameof(StreamChunk))),
            dispatcher.RegisterHandler<ReplyWritten>(written =>
                ReadIfAnsweredMore(
                    written.TopicId, written.Piece.MessageId, OnThePage(written)?.Tools, nameof(ReplyWritten))),
            dispatcher.RegisterHandler<StreamCompleted>(ended =>
            {
                lock (_gate)
                {
                    _answered.Remove(ended.TopicId);
                }

                ReadIfShown(ended.TopicId, nameof(StreamCompleted));
            }));
    }

    // Whole, where what was written is a piece of it.
    private ChatMessageModel? OnThePage(ReplyWritten written) =>
        _messages.State.For(written.TopicId).Messages.LastOrDefault(m => m.MessageId == written.Piece.MessageId);

    private void ReadIfAnsweredMore(string topicId, string? messageId, IReadOnlyList<ToolCallStep>? tools, string moment)
    {
        if (AnsweredMore(topicId, messageId ?? "", tools?.Sum(Answers) ?? 0))
        {
            ReadIfShown(topicId, moment);
        }
    }

    private static int Answers(ToolCallStep call) =>
        (call.HasAnswered ? 1 : 0) + (call.Steps?.Count(step => step.Tool is { HasAnswered: true }) ?? 0);

    // A message arrives with everything it has so far, so most of what is written says nothing new of
    // its calls.
    private bool AnsweredMore(string topicId, string messageId, int answered)
    {
        if (answered == 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (!_answered.TryGetValue(topicId, out var messages))
            {
                _answered[topicId] = messages = [];
            }

            if (answered <= messages.GetValueOrDefault(messageId))
            {
                return false;
            }

            messages[messageId] = answered;
            return true;
        }
    }

    // A conversation not on screen is asked about when it is opened.
    private void ReadIfShown(string topicId, string moment)
    {
        if (_topics.State.SelectedTopicId == topicId)
        {
            Read(topicId, moment);
        }
    }

    private void Read(string topicId, string moment)
    {
        lock (_gate)
        {
            if (!_asking.TryAdd(topicId, false))
            {
                _asking[topicId] = true;
                return;
            }
        }

        ReadAsync(topicId).LogFaults(_logger, moment);
    }

    private async Task ReadAsync(string topicId)
    {
        try
        {
            do
            {
                await AskAsync(topicId);
            } while (AskedAgain(topicId));
        }
        catch
        {
            lock (_gate)
            {
                _asking.Remove(topicId);
            }

            throw;
        }
    }

    // Whether the conversation was asked about since its last question went out. Where it was not,
    // nothing is asking any more, said in the same step: a moment between the two would be lost.
    private bool AskedAgain(string topicId)
    {
        lock (_gate)
        {
            if (_asking[topicId])
            {
                _asking[topicId] = false;
                return true;
            }

            _asking.Remove(topicId);
            return false;
        }
    }

    // Quiet when it cannot be asked, and when the hub will not say (one from before the count, or a
    // conversation no longer this person's to see): what is shown stays, and the next moment asks again.
    private async Task AskAsync(string topicId)
    {
        if (_topics.State.Find(topicId) is not { } topic)
        {
            return;
        }

        try
        {
            if (await _topicService.GetConversationUsageAsync(topic.AgentId, topic.ChatId, topic.ThreadId) is { IsLive: true } answered)
            {
                _dispatcher.Dispatch(new ConversationUsageRead(topicId, answered.Value));
            }
        }
        catch (HubException refused)
        {
            _logger.LogInformation("Usage of topic {TopicId} not read: {Reason}", topicId, refused.Message);
        }
    }

    public void Dispose() => _registrations.Dispose();
}