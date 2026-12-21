using System.Reactive.Disposables;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Usage;

namespace WebChat.Client.State.Effects;

// What the conversation on screen has cost and reads as, asked of the hub whenever it may have changed:
// as the conversation is opened or the page comes back live on it, as its reply ends, and each time a
// call of the reply being read answers. The agent counts a round before it runs the round's calls, so
// a call's answer is the first a page hears of a round being over, and a long turn's conversation is
// seen to grow while it works rather than all at once at the end.
//
// One question a conversation at a time: answers on their way together are not promised to land in the
// order they were asked, so what asks meanwhile is answered by one more question after it.
public sealed class ConversationUsageEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topics;
    private readonly ITopicService _topicService;
    private readonly ILogger<ConversationUsageEffect> _logger;
    private readonly IDisposable _registrations;

    // Handlers run wherever an action was dispatched from, a stream's reader among them.
    private readonly Lock _gate = new();

    // Each conversation being asked about, and whether it was asked about again since.
    private readonly Dictionary<string, bool> _asking = [];

    // How many calls of the message a reply is writing had answered when it was last looked at.
    private readonly Dictionary<string, (string? MessageId, int Answered)> _answered = [];

    public ConversationUsageEffect(
        Dispatcher dispatcher, TopicsStore topics, ConnectionStore connection, ITopicService topicService,
        ILogger<ConversationUsageEffect> logger)
    {
        _dispatcher = dispatcher;
        _topics = topics;
        _topicService = topicService;
        _logger = logger;
        _registrations = new CompositeDisposable(
            ShownTopicCatchUp.Subscribe(dispatcher, topics, connection, (topicId, moment) => Read(topicId, moment)),
            dispatcher.RegisterHandler<StreamChunk>(chunk =>
            {
                if (AnsweredMore(chunk))
                {
                    ReadIfShown(chunk.TopicId, nameof(StreamChunk));
                }
            }),
            dispatcher.RegisterHandler<StreamCompleted>(ended =>
            {
                lock (_gate)
                {
                    _answered.Remove(ended.TopicId);
                }

                ReadIfShown(ended.TopicId, nameof(StreamCompleted));
            }));
    }

    // A chunk carries everything its message has so far, so most say nothing new of its calls.
    private bool AnsweredMore(StreamChunk chunk)
    {
        var count = chunk.Tools?.Count(tool => tool.HasAnswered) ?? 0;
        lock (_gate)
        {
            var before = _answered.GetValueOrDefault(chunk.TopicId);
            _answered[chunk.TopicId] = (chunk.MessageId, count);
            return count > 0 && (chunk.MessageId, count) != before;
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