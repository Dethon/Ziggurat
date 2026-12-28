using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Helpers;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// A conversation put somewhere else in the person's list. Its row stands where it was dropped before the hub
// answers, by the hub's own rule over the topics held here; the hub's news then says its place among all of
// them. A move the hub did not take is undone, unless the row was moved again since.
public sealed class TopicMoveEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topicsStore;
    private readonly ITopicService _topicService;
    private readonly IDisposable _moveTopicRegistration;

    public TopicMoveEffect(
        Dispatcher dispatcher,
        TopicsStore topicsStore,
        ITopicService topicService,
        ILogger<TopicMoveEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _topicService = topicService;

        _moveTopicRegistration = dispatcher.RegisterHandler<MoveTopic>(action =>
            HandleMoveTopicAsync(action.TopicId, action.AfterTopicId).LogFaults(logger, nameof(MoveTopic)));
    }

    public async Task HandleMoveTopicAsync(string topicId, string? afterTopicId)
    {
        var state = _topicsStore.State;
        var others = state.Topics.Where(t => t.TopicId != topicId).Select(t => t.Place).ToList();
        if (!state.IsOrdinary
            || state.Topics.FirstOrDefault(t => t.TopicId == topicId) is not { } topic
            || TopicPlace.RankStraightAfter(others, afterTopicId) is not { } rank)
        {
            return;
        }

        _dispatcher.Dispatch(new UpdateTopic(topic.WithRank(rank)));

        // Put after the last row of a list that goes on, it stands past what has been read of it.
        if (_topicsStore.State.Paging.Listed.All(t => t.TopicId != topicId))
        {
            _dispatcher.Dispatch(new LoadMoreTopics());
        }

        try
        {
            var answered = await _topicService.MoveTopicAsync(topic.AgentId, topic.ChatId, topicId, afterTopicId);
            if (!answered.IsLive)
            {
                Undo(topicId, rank, topic.Rank, NotLiveToast.Message);
            }
        }
        catch (HubException refused)
        {
            Undo(topicId, rank, topic.Rank, HubRefusal.MessageOf(refused));
        }
    }

    private void Undo(string topicId, string moved, string? before, string why)
    {
        if (_topicsStore.State.Find(topicId) is { } topic && topic.Rank == moved)
        {
            _dispatcher.Dispatch(new UpdateTopic(topic.WithRank(before)));
        }

        _dispatcher.Dispatch(new ShowError(why));
    }

    public void Dispose() => _moveTopicRegistration.Dispose();
}