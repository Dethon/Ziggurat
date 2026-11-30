using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Helpers;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// Archiving a topic, or taking it back. The answer moves no row: the hub tells everyone listing the
// topic, this page among them, and what it tells is ordered with whatever brings the topic back.
public sealed class TopicArchiveEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topicsStore;
    private readonly ITopicService _topicService;
    private readonly IDisposable _archiveTopicRegistration;

    public TopicArchiveEffect(
        Dispatcher dispatcher,
        TopicsStore topicsStore,
        ITopicService topicService,
        ILogger<TopicArchiveEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _topicService = topicService;

        _archiveTopicRegistration = dispatcher.RegisterHandler<ArchiveTopic>(action =>
            HandleArchiveTopicAsync(action.TopicId, action.Archived)
                .LogFaults(logger, nameof(ArchiveTopic)));
    }

    public async Task HandleArchiveTopicAsync(string topicId, bool archived)
    {
        var topic = _topicsStore.State.Find(topicId);
        if (topic is null || topic.ArchivedByHand == archived)
        {
            return;
        }

        try
        {
            var answered = await _topicService.SetTopicArchivedAsync(topic.AgentId, topic.ChatId, topicId, archived);
            if (!answered.IsLive)
            {
                _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            }
        }
        catch (HubException refused)
        {
            _dispatcher.Dispatch(new ShowError(HubRefusal.MessageOf(refused)));
        }
    }

    public void Dispose()
    {
        _archiveTopicRegistration.Dispose();
    }
}