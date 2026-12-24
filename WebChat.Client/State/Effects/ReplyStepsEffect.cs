using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// A conversation is opened on its outline; what is inside a reply's group is read as the group is opened. The
// group asks each time it is drawn, so what is on its way already is not asked for again.
public sealed class ReplyStepsEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topics;
    private readonly ITopicService _topicService;
    private readonly IChatLiveConnection _connection;
    private readonly IDisposable _registration;
    private readonly Lock _gate = new();
    private readonly HashSet<(string TopicId, string EntryId)> _onTheirWay = [];

    public ReplyStepsEffect(
        Dispatcher dispatcher, TopicsStore topics, ITopicService topicService, IChatLiveConnection connection,
        ILogger<ReplyStepsEffect> logger)
    {
        _dispatcher = dispatcher;
        _topics = topics;
        _topicService = topicService;
        _connection = connection;
        _registration = dispatcher.RegisterHandler<StepsWanted>(
            wanted => ReadAsync(wanted.TopicId, wanted.EntryIds).LogFaults(logger, nameof(StepsWanted)));
    }

    private async Task ReadAsync(string topicId, IReadOnlyList<string> entryIds)
    {
        IReadOnlyList<string> asked;
        lock (_gate)
        {
            asked = [.. entryIds.Where(id => _onTheirWay.Add((topicId, id)))];
        }

        if (asked.Count == 0)
        {
            return;
        }

        IReadOnlyList<EntrySteps> steps = [];
        try
        {
            steps = await StepsOfAsync(topicId, asked);
        }
        catch (HubException)
        {
            // Said on the group, which offers to ask again.
        }
        finally
        {
            // Before the answer is told: what is drawn from it may ask again at once.
            lock (_gate)
            {
                _onTheirWay.ExceptWith(asked.Select(id => (topicId, id)));
            }
        }

        _dispatcher.Dispatch(new StepsRead(topicId, asked, steps));
    }

    // Opened while the connection is being made or rebuilt, a group waits that out as a conversation does.
    private async Task<IReadOnlyList<EntrySteps>> StepsOfAsync(string topicId, IReadOnlyList<string> entryIds)
    {
        if (_topics.State.Find(topicId) is not { } topic)
        {
            return [];
        }

        var read = await _topicService.GetStepsAsync(topic.AgentId, topic.ChatId, topic.ThreadId, entryIds);
        if (!read.IsLive && await _connection.EnsureLiveAsync())
        {
            read = await _topicService.GetStepsAsync(topic.AgentId, topic.ChatId, topic.ThreadId, entryIds);
        }

        return read.Value ?? [];
    }

    public void Dispose() => _registration.Dispose();
}