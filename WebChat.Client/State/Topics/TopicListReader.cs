using System.Collections.Concurrent;
using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State.Space;

namespace WebChat.Client.State.Topics;

// The one way the list is read from the hub. A caller says what it wants of the list on screen (all of it again
// from the top, more of it, what was last written to) and nothing else. Which list that is, and whether an
// answer is still that list's once it is here, is settled in this one place: the effects that each settled it
// for themselves had each forgotten a different part.
public sealed class TopicListReader(
    IDispatcher dispatcher,
    TopicsStore topicsStore,
    SpaceStore spaceStore,
    ITopicService topicService,
    IStreamResumeService streamResumeService,
    TimeProvider timeProvider,
    ILogger<TopicListReader> logger) : IDisposable
{
    private static readonly TimeSpan _typingPause = TimeSpan.FromMilliseconds(250);

    // The pages on their way, each with whether it landed. Kept per page and not as one flag: that held a new
    // list's ask back for the old list's page, which is dropped when it comes, and nobody asks for the new
    // list's twice.
    private readonly ConcurrentDictionary<PageAsk, TaskCompletionSource<bool>> _onTheirWay = new();
    private ITimer? _typing;

    // The first page, replacing what is held, cursor included. Nothing while no agent is picked: there is no
    // list to read, and calling it empty would answer for the first load, which has yet to pick one.
    public Task ReadFromTopAsync() =>
        ListOnScreen() is { } range ? ReadAsync(new PageAsk(range, Cursor: null)) : Task.CompletedTask;

    // A search is a hub call, so one is not made on every keystroke: the pause is what turns a typed word into
    // one search rather than one per letter. The store already holds the latest query, so the read that finally
    // runs asks for what was last typed.
    public void ReadFromTopOnceTypingPauses()
    {
        _typing?.Dispose();
        _typing = timeProvider.CreateTimer(
            _ => ReadFromTopAsync().LogFaults(logger, nameof(SearchTopics)), null, _typingPause, Timeout.InfiniteTimeSpan);
    }

    // The page below the cursor, if the list goes on.
    public Task ReadFurtherAsync() =>
        ListOnScreen() is { } range && topicsStore.State.Paging is { HasMore: true, Cursor: { } cursor }
            ? ReadAsync(new PageAsk(range, cursor))
            : Task.CompletedTask;

    // New activity, merged in rather than replacing the list, and moving no row of it. Only the ordinary list is refreshed this way: a
    // search and the archive are answers to a question the person asked, and rows arriving into them unasked
    // would be a different list than the one they are reading. Never a page already on its way, which may have
    // been read before the activity.
    public async Task RefreshNewestAsync()
    {
        if (ListOnScreen() is not { IsOrdinary: true } range
            || await FetchAsync(new PageAsk(range, Cursor: null), () => range.FetchNewestAsync(topicService)) is not { } page)
        {
            return;
        }

        // Upserted one by one, so a row already held gains the new copy in place instead of a second row, and
        // the cursor the person has paged down to survives.
        page.Topics.ToList().ForEach(topic => dispatcher.Dispatch(new UpdateTopic(topic)));
    }

    // Asks for one page overlap by nature: scrolling asks for as long as the person keeps moving, a list too
    // short to scroll asks each time it is drawn, and a connection renewed for an access change has two effects
    // read the list again. They share the page on its way. If the connection was lost under it, whoever counted
    // on it is still owed one: its own ask was never made, and nobody makes it again.
    private async Task<bool> ReadAsync(PageAsk ask)
    {
        var landing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onItsWay = _onTheirWay.GetOrAdd(ask, landing);
        var shared = onItsWay != landing;
        if (!shared)
        {
            _ = BringAsync(ask, landing);
        }

        return await onItsWay.Task || (shared && IsOnScreen(ask) && await ReadAsync(ask));
    }

    private async Task BringAsync(PageAsk ask, TaskCompletionSource<bool> landing)
    {
        var landed = FetchAndLandAsync(ask);
        await Task.WhenAny(landed);
        _onTheirWay.TryRemove(ask, out _);
        landing.SetFromTask(landed);
    }

    private async Task<bool> FetchAndLandAsync(PageAsk ask)
    {
        if (await FetchAsync(ask, () => ask.Range.FetchPageAsync(topicService, ask.Cursor)) is not { } page)
        {
            return false;
        }

        dispatcher.Dispatch<IAction>(ask.Cursor is null
            ? new TopicsLoaded(page.Topics, page.NextCursor)
            : new TopicsPageAppended(page.Topics, page.NextCursor));

        // A page costs its rows and nothing per conversation: a transcript is fetched when its conversation is
        // opened, and which replies are in flight comes with the page. For a topic further down the list that is
        // the only moment the client learns the row exists at all.
        TopicPageStreams.ResumeReported(page.Topics, page.LiveTopicIds, streamResumeService, logger);
        return true;
    }

    // What an answer says of the list on screen, or null when it says nothing of it. Not live is not an empty
    // page: stored as one it would empty the sidebar, or end the range and leave the rest of the list
    // unreachable, and becoming live reads the list again anyway.
    private async Task<FetchedPage?> FetchAsync(PageAsk ask, Func<Task<HubResult<TopicPage>>> call)
    {
        var goneWhenAsked = topicsStore.State.Removals;
        var answer = await call();

        return answer is { IsLive: true, Value: { } page } && IsOnScreen(ask)
            ? new FetchedPage(
                topicsStore.State.Removals.LeaveOf(page, goneWhenAsked), page.NextCursor, page.LiveTopicIds)
            : null;
    }

    // A page goes on from the cursor it was fetched below and no other: once a first page has replaced the list,
    // one still on its way is a continuation of nothing.
    private bool IsOnScreen(PageAsk ask) =>
        ask.Range == ListOnScreen() && (ask.Cursor is null || ask.Cursor == topicsStore.State.Paging.Cursor);

    private TopicRange? ListOnScreen() => TopicRange.Of(topicsStore.State, spaceStore.State.CurrentSlug);

    public void Dispose() => _typing?.Dispose();

    private sealed record PageAsk(TopicRange Range, string? Cursor);

    private sealed record FetchedPage(
        IReadOnlyList<StoredTopic> Topics, string? NextCursor, IReadOnlyList<string>? LiveTopicIds);
}