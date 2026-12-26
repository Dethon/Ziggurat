using Domain.DTOs.WebChat;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.State;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.State;

// Which read of the list each of these is. How a read lands is TopicListReaderTests'.
public sealed class TopicPagingEffectTests : IDisposable
{
    private readonly CallRecorder _calls = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly SpaceStore _spaceStore;
    private readonly FakeTopicService _topicService;
    private readonly FakeTimeProvider _clock = new();
    private readonly RecordingLogger<TopicPagingEffect> _logger = new();
    private readonly TopicListReader _list;
    private readonly TopicPagingEffect _effect;

    public TopicPagingEffectTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _spaceStore = new SpaceStore(_dispatcher);
        _topicService = new FakeTopicService(_calls) { PageSize = 1 };
        _topicService.SeedTopic(TestChat.Topic("topic-1"));
        _list = new TopicListReader(
            _dispatcher, _topicsStore, _spaceStore, _topicService, new FakeStreamResumeService(), _clock,
            new RecordingLogger<TopicListReader>());
        _effect = new TopicPagingEffect(_dispatcher, _list, _logger);
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
    }

    [Fact]
    public void ShowingTheArchive_ReadsItFromTheTop()
    {
        _dispatcher.Dispatch(new ShowArchivedTopics(true));

        _calls.Calls.ShouldBe(["archived:agent-1"]);
    }

    [Fact]
    public void FilteringTheList_ReadsItFromTheTopUnderTheFilter()
    {
        _dispatcher.Dispatch(new FilterTopics(TopicFilter.Of("fran")));

        _calls.Calls.ShouldBe(["topics:agent-1:of-fran"]);
    }

    [Fact]
    public void Searching_ReadsFromTheTopOnceTypingPauses()
    {
        _dispatcher.Dispatch(new SearchTopics("Topic"));
        _calls.Calls.ShouldBeEmpty();

        _clock.Advance(TimeSpan.FromSeconds(1));

        _calls.Calls.ShouldBe(["search:Topic"]);
    }

    [Fact]
    public async Task TheEndOfTheListReached_ReadsFurther()
    {
        await _list.ReadFromTopAsync();
        var cursor = _topicsStore.State.Paging.Cursor;
        _calls.Reset();

        _dispatcher.Dispatch(new LoadMoreTopics());

        _calls.Calls.ShouldBe([$"topics:agent-1:{cursor}"]);
    }

    // A page left in the background and looked at again asks nothing by itself while its connection held,
    // and what it shows of the list is then as old as the last thing told to it: the top is read again,
    // which is also what says which conversations were read elsewhere meanwhile (ShownNotificationsEffect).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewActivity_AndThePageSeenAgain_RefreshTheTopInPlace(bool seenAgain)
    {
        await _list.ReadFromTopAsync();
        var cursor = _topicsStore.State.Paging.Cursor;
        _topicService.SeedTopic(TestChat.Topic("topic-2", chatId: 2, threadId: 2) with { LastMessageAt = DateTimeOffset.MaxValue.AddDays(-1) });

        _dispatcher.Dispatch<IAction>(seenAgain ? new PageVisible() : new RefreshTopicList());

        await Tests.Eventually.Until(() => _topicsStore.State.Topics.Count == 2, "the new row to join the one held");
        _topicsStore.State.Paging.Cursor.ShouldBe(cursor);
    }

    [Fact]
    public async Task ARefusedRead_IsLoggedRatherThanDiscarded()
    {
        _topicService.ThrowOnGetAllTopics = new InvalidOperationException("topic list unavailable");

        _dispatcher.Dispatch(new ShowArchivedTopics(true));

        (await _logger.WaitForEntryAsync()).Exception!.Message.ShouldBe("topic list unavailable");
    }

    public void Dispose()
    {
        _effect.Dispose();
        _list.Dispose();
        _topicsStore.Dispose();
        _spaceStore.Dispose();
    }
}