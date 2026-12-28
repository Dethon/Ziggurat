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

public sealed class TopicMoveEffectTests : IDisposable
{
    private static readonly DateTimeOffset _start = new(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly ToastStore _toastStore;
    private readonly FakeTopicService _topicService = new();
    private readonly TopicMoveEffect _effect;

    public TopicMoveEffectTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _toastStore = new ToastStore(_dispatcher);
        _effect = new TopicMoveEffect(_dispatcher, _topicsStore, _topicService, new RecordingLogger<TopicMoveEffect>());
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        GivenTheList(cursor: null);
    }

    // A row that sprang back while the hub was asked would read as a move that failed.
    [Theory]
    [InlineData("a", "c", "cab")]
    [InlineData("a", null, "acb")]
    [InlineData("c", "a", "bac")]
    public async Task AMovedConversation_StandsWhereItWasDropped_BeforeTheHubAnswers(string moved, string? after, string order)
    {
        _topicService.MoveGate = new TaskCompletionSource();

        _dispatcher.Dispatch(new MoveTopic(moved, after));

        Listed.ShouldBe(order);
        _topicService.Moves.ShouldBe([("agent-1", 10L, moved, after)]);
        _topicService.MoveGate.SetResult();
        await Tests.Eventually.Settle();
        Listed.ShouldBe(order);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMoveTheHubDidNotTake_IsUndone_AndSaysWhy(bool notLive)
    {
        _topicService.NotLive = notLive;
        _topicService.ThrowOnMove = notLive
            ? null
            : new HubException($"An unexpected error occurred. HubException: {TopicRefusals.ListChanged}");

        await _effect.HandleMoveTopicAsync("a", null);

        Listed.ShouldBe("cba");
        _toastStore.State.Toasts.Single().Message.ShouldBe(notLive ? NotLiveToast.Message : TopicRefusals.ListChanged);
    }

    [Fact]
    public async Task AMoveRefusedAfterAnotherOfTheSameRow_LeavesTheLaterOne()
    {
        var first = new TaskCompletionSource();
        _topicService.MoveGate = first;
        var refused = _effect.HandleMoveTopicAsync("a", null);
        _topicService.MoveGate = null;
        await _effect.HandleMoveTopicAsync("a", "c");

        first.SetException(new HubException(TopicRefusals.ListChanged));
        await refused;

        Listed.ShouldBe("cab");
    }

    // Put after the last row of a list that goes on, it stands past what was read: the next page brings it.
    [Fact]
    public async Task AConversationPutAfterTheLastRowRead_AsksForTheRowsBelow()
    {
        GivenTheList(cursor: Topic("a", 0).Place.ToString());
        var asked = 0;
        using var asking = _dispatcher.RegisterHandler<LoadMoreTopics>(_ => asked++);

        await _effect.HandleMoveTopicAsync("c", "a");
        asked.ShouldBe(1);

        await _effect.HandleMoveTopicAsync("b", null);
        asked.ShouldBe(1);
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("search")]
    public async Task ARowOfAnythingButTheOrdinaryList_IsNotMoved(string shown)
    {
        _dispatcher.Dispatch<IAction>(shown == "archive" ? new ShowArchivedTopics(true) : new SearchTopics("a"));
        GivenTheList(cursor: null);

        await _effect.HandleMoveTopicAsync("a", null);

        _topicService.Moves.ShouldBeEmpty();
    }

    private string Listed => string.Concat(_topicsStore.State.Paging.Listed.Select(t => t.TopicId));

    private void GivenTheList(string? cursor) => _dispatcher.Dispatch(new TopicsLoaded(
        [.. new[] { Topic("a", 0), Topic("b", 1), Topic("c", 2) }.Select(StoredTopic.FromMetadata)], cursor));

    private static TopicMetadata Topic(string id, int minutes) =>
        new(id, 10, 20, "agent-1", id, _start.AddMinutes(minutes), null);

    public void Dispose()
    {
        _effect.Dispose();
        _topicsStore.Dispose();
        _toastStore.Dispose();
    }
}