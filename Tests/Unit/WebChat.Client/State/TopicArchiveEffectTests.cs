using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

public sealed class TopicArchiveEffectTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly ToastStore _toastStore;
    private readonly FakeTopicService _topicService = new();
    private readonly TopicArchiveEffect _effect;

    public TopicArchiveEffectTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _toastStore = new ToastStore(_dispatcher);
        _effect = new TopicArchiveEffect(
            _dispatcher, _topicsStore, _topicService, new RecordingLogger<TopicArchiveEffect>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArchivingATopicOrTakingItBack_AsksTheServer(bool archived)
    {
        GivenTopic(archivedByHand: !archived);

        _dispatcher.Dispatch(new ArchiveTopic("topic-1", archived));

        await TestChat.Eventually(() => _topicService.ArchivedChanges.Count == 1);
        _topicService.ArchivedChanges.ShouldBe([("agent-1", 10L, "topic-1", archived)]);
    }

    // The row moves on the hub's news, which is told to this page too: moved here as well, a reply that
    // brought the topic back before this call's answer landed would be undone on this page alone.
    [Fact]
    public async Task TheAnswerItself_MovesNoRow()
    {
        GivenTopic(archivedByHand: false);

        await _effect.HandleArchiveTopicAsync("topic-1", archived: true);

        _topicsStore.State.Topics.Single().ArchivedByHand.ShouldBeFalse();
    }

    [Fact]
    public async Task AskingForWhatTheTopicAlreadyIs_SendsNothing()
    {
        GivenTopic(archivedByHand: true);

        await _effect.HandleArchiveTopicAsync("topic-1", archived: true);

        _topicService.ArchivedChanges.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnArchivingTheServerNeverHeard_SaysSo()
    {
        GivenTopic(archivedByHand: false);
        _topicService.NotLive = true;

        await _effect.HandleArchiveTopicAsync("topic-1", archived: true);

        _toastStore.State.Toasts.Single().Message.ShouldBe(NotLiveToast.Message);
    }

    [Fact]
    public async Task ARefusedArchiving_SaysWhyInTheHubsWords()
    {
        GivenTopic(archivedByHand: false);
        _topicService.ThrowOnSetArchived =
            new HubException($"An unexpected error occurred. HubException: {TopicRefusals.ReplyRunning}");

        await _effect.HandleArchiveTopicAsync("topic-1", archived: true);

        _toastStore.State.Toasts.Single().Message.ShouldBe(TopicRefusals.ReplyRunning);
    }

    private void GivenTopic(bool archivedByHand) => _dispatcher.Dispatch(new TopicsLoaded([new StoredTopic
    {
        TopicId = "topic-1",
        ChatId = 10,
        ThreadId = 20,
        AgentId = "agent-1",
        Name = "Plum jam",
        CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        ArchivedByHand = archivedByHand
    }]));

    public void Dispose()
    {
        _effect.Dispose();
        _topicsStore.Dispose();
        _toastStore.Dispose();
    }
}