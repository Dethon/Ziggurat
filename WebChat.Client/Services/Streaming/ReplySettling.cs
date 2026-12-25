using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Topics;

namespace WebChat.Client.Services.Streaming;

// What is read of a conversation once a reply of it ends.
internal sealed class ReplySettling(
    IDispatcher dispatcher,
    ITopicService topicService,
    TopicsStore topicsStore,
    MessagesStore messagesStore,
    IPageVisibility pageVisibility)
{
    // What the reply's end leaves to read is all the store's: the names of the bubbles it drew, the
    // count the conversation is read up to, and its row's preview, position and badge, none of which
    // this client can work out for itself. The agent keeps the turn as its stream ends, not before,
    // so a read at the end could beat the keep and leave the row without its preview until a reload.
    // They are read once the history shows the turn kept, or once the asking gives up. A topic
    // nobody is looking at keeps its badge.
    public async Task SettleAsync(StoredTopic topic)
    {
        try
        {
            await LearnEntryIdsAsync(topic);
            await MarkReadIfViewedAsync(topic);
            dispatcher.Dispatch(new RefreshTopicList());
        }
        catch (Exception)
        {
            // The next read of the conversation settles what this could not.
        }
    }

    // On screen is not looked at: on a page behind another app the reply is unread, and reading it there
    // took its badge and its notification from the person's other devices. The page reads it as it is
    // seen again (TopicSelectionEffect).
    private async Task MarkReadIfViewedAsync(StoredTopic topic)
    {
        if (topicsStore.State.SelectedTopicId != topic.TopicId || await pageVisibility.IsHiddenAsync())
        {
            return;
        }

        await topicService.MarkTopicReadAsync(topic.AgentId, topic.ChatId, topic.TopicId);
    }

    // A turn the person stopped is kept by the agent after the stop ended its stream, and any turn can be
    // kept a while after its stream ends on a busy host, so the first read can come before it: asked
    // again, a little later each time, until what the page drew is named. Six seconds of asking ran out
    // before a loaded agent kept a reply, and the row read after it never got the reply's preview.
    private static readonly TimeSpan[] _learnAgainAfter =
    [
        TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)
    ];

    public async Task LearnEntryIdsAsync(StoredTopic topic)
    {
        try
        {
            foreach (var wait in _learnAgainAfter)
            {
                await Task.Delay(wait);
                var revision = messagesStore.State.Revision;
                var history = await topicService.GetHistoryAsync(topic.AgentId, topic.ChatId, topic.ThreadId);
                if (!history.IsLive)
                {
                    return;
                }

                dispatcher.Dispatch(new EntryIdsLearned(topic.TopicId, history.Value!, revision));
                // A call drawn last with nothing said under it is a reply whose words this page never got
                // (it ended while the page was taking it up again): not read yet, however much is named.
                var drawn = messagesStore.State.MessagesByTopic.GetValueOrDefault(topic.TopicId, []);
                var endsOnACallAlone = drawn.LastOrDefault() is
                { Role: "assistant", EntryId: null, IsError: false, NoReply: false, Tools.Count: > 0 } last
                    && string.IsNullOrEmpty(last.Content);
                if (!endsOnACallAlone
                    && drawn.All(m => m.EntryId is not null || m.IsError || m.NoReply
                                      || (string.IsNullOrEmpty(m.Content) && m.Attachments is not { Count: > 0 })))
                {
                    return;
                }
            }
        }
        catch (Exception)
        {
            // Nobody awaits this: unnamed bubbles only lack their actions until the topic is next read.
        }
    }
}