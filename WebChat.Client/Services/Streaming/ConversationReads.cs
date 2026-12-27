using System.Collections.Concurrent;
using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;

namespace WebChat.Client.Services.Streaming;

// Every read of a conversation's history a page makes. A caller says why it reads; what the answer may take off the page,
// name or put in is decided here.
//
// Nothing here waits for the agent to keep a turn: whatever a stream tells is kept before it is told, and what a stop cut
// is told apart once it is (StopSettled).
public sealed class ConversationReads(
    IDispatcher dispatcher,
    ITopicService topicService,
    TopicsStore topicsStore,
    MessagesStore messagesStore,
    IPageVisibility pageVisibility,
    ILogger<ConversationReads> logger)
{
    // How often each conversation was told changed with no stream to say how, whether or not this page shows it.
    private readonly ConcurrentDictionary<string, int> _told = [];

    // Opened with nothing of it read. Words sent meanwhile are on the page already, and their turn is in no history yet:
    // what was said before goes in beside them, since drawn whole it would take them off.
    public async Task OpenedAsync(StoredTopic topic)
    {
        if (await ReadAsync(topic) is not { } read)
        {
            return;
        }

        dispatcher.Dispatch<IAction>(messagesStore.State.For(topic.TopicId) is { IsTheDevicesCopy: false, Messages.Count: 0 }
            ? MessagesLoaded.Of(topic.TopicId, read.History)
            : read.Names(topic));
    }

    // For a resume to draw in one step with the reply it takes up. Null when the hub cannot be asked.
    public async Task<IReadOnlyList<ChatHistoryMessage>?> ForAResumeAsync(StoredTopic topic) =>
        (await ReadAsync(topic))?.History;

    // Names what the page drew, and puts in any turn no wire brought here.
    public async Task CatchUpAsync(StoredTopic topic)
    {
        if (await ReadAsync(topic) is { } read)
        {
            dispatcher.Dispatch(read.Names(topic));
            dispatcher.Dispatch(new ReplySettled(topic.TopicId));
        }
    }

    // What a reply's end leaves to read is all the store's: the names of the bubbles it drew, the count the conversation is
    // read up to, and its row's preview, position and badge, none of which this client can work out for itself. Awaited by
    // nobody who could do anything about it failing: unnamed bubbles only lack their actions until the topic is next read.
    public async Task ReplyOverAsync(StoredTopic topic)
    {
        try
        {
            await CatchUpAsync(topic);
            await MarkReadIfViewedAsync(topic);
            dispatcher.Dispatch(new RefreshTopicList());
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Topic {TopicId} was not read as its reply ended", topic.TopicId);
        }
    }

    // What the stop cut was in no history as the reply's stream ended, nor its row's preview in any list. Every page that
    // lists the conversation is told, and one that does not show it has its row alone to read again.
    public async Task StopSettledAsync(string topicId)
    {
        ToldChanged(topicId);
        if (IsShown(topicId) is { } topic)
        {
            await ReplyOverAsync(topic);
        }
        else
        {
            dispatcher.Dispatch(new RefreshTopicList());
        }
    }

    // Told to everyone who may see the conversation, the page that rewrote it included. `gone`: what went by names the page
    // may have drawn it under and not read a better one for yet.
    public async Task RewrittenElsewhereAsync(string topicId, IReadOnlyList<string>? gone = null)
    {
        ToldChanged(topicId);
        if (IsShown(topicId) is { } topic)
        {
            await ReadAgainAsync(topic, sayWhatIsGone: read => read.Asked.EntryIds.Union(gone ?? []).ToHashSet());
        }
    }

    private void ToldChanged(string topicId) => _told.AddOrUpdate(topicId, 1, (_, told) => told + 1);

    // One the page has not read is left to whoever reads it first, whose answer may be on its way from before the change.
    private StoredTopic? IsShown(string topicId) =>
        messagesStore.State.For(topicId).IsHeld ? topicsStore.State.Find(topicId) : null;

    // Asked for from this page; `rewrite` says whether it was made. The hub makes none while a turn runs or waits to be kept,
    // so of what the page showed before one that was, whatever the history lacks is gone, named or not. Refused, the page may
    // be showing the very reply it was refused for.
    public async Task<bool> RewriteAsync(StoredTopic topic, Func<Task<bool>> rewrite)
    {
        var before = messagesStore.State.For(topic.TopicId).Names;
        var made = await rewrite();
        await ReadAgainAsync(topic, sayWhatIsGone: read => made ? before : read.Asked.EntryIds);
        return made;
    }

    private async Task ReadAgainAsync(StoredTopic topic, Func<Read, IReadOnlySet<string>> sayWhatIsGone)
    {
        if (await ReadAsync(topic) is { } read)
        {
            dispatcher.Dispatch(new ConversationReadAgain(topic.TopicId, read.History, sayWhatIsGone(read)));
        }
    }

    // One overtaken by the word of a change may hold the conversation as it was before it, and is asked again before
    // anybody draws it. Null when the hub cannot be asked.
    private async Task<Read?> ReadAsync(StoredTopic topic)
    {
        while (true)
        {
            var told = _told.GetValueOrDefault(topic.TopicId);
            var asked = messagesStore.State.For(topic.TopicId);
            var history = await topicService.GetHistoryAsync(topic.AgentId, topic.ChatId, topic.ThreadId);
            if (!history.IsLive)
            {
                return null;
            }

            if (_told.GetValueOrDefault(topic.TopicId) == told)
            {
                return new Read(history.Value!, asked);
            }
        }
    }

    // On screen is not looked at: on a page behind another app the reply is unread, and reading it there
    // took its badge and its notification from the person's other devices. The page reads it as it is
    // seen again (TopicSelectionEffect).
    private async Task MarkReadIfViewedAsync(StoredTopic topic)
    {
        if (topicsStore.State.SelectedTopicId == topic.TopicId && !await pageVisibility.IsHiddenAsync())
        {
            await topicService.MarkTopicReadAsync(topic.AgentId, topic.ChatId, topic.TopicId);
        }
    }

    // Asked: what the page showed as the history was asked for.
    private sealed record Read(IReadOnlyList<ChatHistoryMessage> History, PageConversation Asked)
    {
        public EntryIdsLearned Names(StoredTopic topic) => new(topic.TopicId, History, Asked.Revision);
    }
}