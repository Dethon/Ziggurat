using Domain.DTOs.Channel;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Helpers;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// A pick in the picker: the last pick always, which the next new conversation is begun on, and the open
// conversation's when one is. Drawn on the row before the hub answers, unlike archiving, because a send right
// after the pick must already go out on it; a pick the hub did not take is undone, unless one came since.
public sealed class TopicConfigEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topicsStore;
    private readonly AgentSettingsStore _settingsStore;
    private readonly ITopicService _topicService;
    private readonly IDisposable _pickModelRegistration;
    private readonly IDisposable _pickEffortRegistration;

    public TopicConfigEffect(
        Dispatcher dispatcher,
        TopicsStore topicsStore,
        AgentSettingsStore settingsStore,
        ITopicService topicService,
        ILogger<TopicConfigEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _settingsStore = settingsStore;
        _topicService = topicService;

        _pickModelRegistration = dispatcher.RegisterHandler<PickModel>(action =>
            PickAsync(action.AgentId, action.TopicId, settings => settings with { Model = action.Model })
                .LogFaults(logger, nameof(PickModel)));
        _pickEffortRegistration = dispatcher.RegisterHandler<PickReasoningEffort>(action =>
            PickAsync(action.AgentId, action.TopicId, settings => settings with { ReasoningEffort = action.Effort })
                .LogFaults(logger, nameof(PickReasoningEffort)));
    }

    private async Task PickAsync(string agentId, string? topicId, Func<AgentModelSettings, AgentModelSettings> pick)
    {
        var state = _topicsStore.State;
        if (state.Agents.FirstOrDefault(a => a.Id == agentId) is not { } agent)
        {
            return;
        }

        if (state.Find(topicId) is not { } topic)
        {
            _dispatcher.Dispatch(new SetAgentSettings(
                agentId, pick(AgentSettingsSelectors.InEffect(_settingsStore.State, null, agent))));
            return;
        }

        // Another person's conversation this one only reads (TopicViewer.MayContinue): the hub would refuse.
        if (!topic.MayContinue(state.Viewer?.UserId))
        {
            return;
        }

        var settings = pick(AgentSettingsSelectors.InEffect(_settingsStore.State, topic, agent));
        _dispatcher.Dispatch(new SetAgentSettings(agentId, settings));

        var before = topic.ConfigPatch;
        var picked = AgentSettingsSelectors.PatchOf(settings, agent);
        if (picked == before)
        {
            return;
        }

        _dispatcher.Dispatch(new UpdateTopic(topic.WithConfigPatch(picked)));
        try
        {
            var answered = await _topicService.SetTopicConfigAsync(topic.AgentId, topic.ChatId, topic.TopicId, picked);
            if (!answered.IsLive)
            {
                Undo(topic.TopicId, picked, before, NotLiveToast.Message);
            }
        }
        catch (HubException refused)
        {
            Undo(topic.TopicId, picked, before, HubRefusal.MessageOf(refused));
        }
    }

    private void Undo(string topicId, AgentConfigPatch? picked, AgentConfigPatch? before, string why)
    {
        if (_topicsStore.State.Find(topicId) is { } topic && topic.ConfigPatch == picked)
        {
            _dispatcher.Dispatch(new UpdateTopic(topic.WithConfigPatch(before)));
        }

        _dispatcher.Dispatch(new ShowError(why));
    }

    public void Dispose()
    {
        _pickModelRegistration.Dispose();
        _pickEffortRegistration.Dispose();
    }
}