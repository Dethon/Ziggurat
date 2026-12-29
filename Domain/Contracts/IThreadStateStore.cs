using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;

namespace Domain.Contracts;

// Topics are kept under their household: a page and a search are of the viewer's household, and a
// read, a mark or a delete by id names the household, so the store never answers one household with
// another's topic. A conversation's own history and the topic it leads to are reached by the
// conversation, whose id is the same whichever household holds it; what that topic says about whose it
// is (TopicViewer) is the caller's to apply.
public interface IThreadStateStore
{
    Task DeleteAsync(AgentKey key);

    // The history gone and the conversation still there: what /clear asks, as against a deletion.
    Task ClearAsync(AgentKey key);

    // Whether the conversation exists at all, asked before anything kept of it elsewhere is removed:
    // a history, a turn that has not written its first message yet, a topic nobody has written to,
    // or one cleared and not spoken to since. False only for one deleted, purged or never had.
    Task<bool> IsKnownAsync(AgentKey key, CancellationToken ct = default);
    Task<ChatMessage[]?> GetMessagesAsync(string key);
    Task<long> GetMessageCountAsync(string key);
    Task<ChatMessage[]?> GetTailMessagesAsync(string key, int maxCount);

    // The line from the message at a place on: what a turn that read up to there finds of it as it ends.
    Task<ChatMessage[]> GetMessagesFromAsync(string key, int index);
    Task SetMessagesAsync(string key, ChatMessage[] messages);
    Task AppendMessagesAsync(string key, IReadOnlyList<ChatMessage> messages);

    // The last count messages taken off the conversation, and off its topic's count: a failed turn
    // that a retry of it replaces. Only while the line is as long as the turn found it: false, and nothing
    // taken, where another writer has added to it since, whose messages its end now is.
    Task<bool> DropTailAsync(string key, int count, int lineLength);
    Task<bool> ExistsAsync(string key, CancellationToken ct = default);

    // A worker's runs are kept under the conversation that ran them (WorkerRunKey) and are that
    // conversation's: appended like any history, kept as long as it is, and deleted or cleared with it.
    // A fork is a conversation of its own, so it is handed copies: its calls are drawn with what their
    // workers did, and its agent can continue a run the copied line names.
    Task CopyRunsAsync(AgentKey from, AgentKey to);

    // Begins a side chat's conversation with everything the main chat's holds (SideChatLine): its line, its workers'
    // runs and the summary it is read through. Nothing of it is a write to the side chat's topic, and a side chat
    // already begun is left as it is.
    Task BeginAsideAsync(AgentKey main, AgentKey side);

    // The line with the versions put aside beside it (HistoryRewrite).
    Task<ConversationHistory> GetConversationAsync(string key);

    // A change a person asked for, made in one transaction with the versions beside the line, and the
    // topic's record left saying what the new line holds. Refused, changing nothing, when the line moved
    // on from what the page saw or a turn is running on it.
    Task<RewriteOutcome> RewriteAsync(string key, HistoryRewrite rewrite);

    // A turn on the conversation reads its line as it starts and appends to it as it ends, and no rewrite
    // is made in between. The expiry is only a backstop for an agent that died mid-turn.
    Task MarkTurnInFlightAsync(string key, TimeSpan expiry);
    Task ClearTurnInFlightAsync(string key);

    // One page of the ordinary list in the viewer's own order (TopicPlace), which nothing written to a topic
    // changes. Sees, filters and spaces are GetTopicPageAsync's. The first page carries beside its rows the
    // topics last written to, wherever they stand: a badge, a running reply and a waiting question are drawn
    // off the topics a page holds, and those are the ones that have any. A row past the cursor is one of them.
    Task<TopicPage> GetRankedTopicPageAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string? cursor, int pageSize,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null);

    // Puts a topic straight after another in the viewer's own order, or at its head after none. Nobody else's
    // order changes, and it is no write to the conversation. Answers the topic as it now stands, null where it
    // is gone or the list no longer holds the one named.
    Task<TopicMetadata?> MoveTopicAsync(
        string agentId, string spaceSlug, TopicViewer viewer, long chatId, string topicId, string? afterTopicId,
        IReadOnlyList<string>? alsoSpaces = null);

    // One page of the topics by last write, most recent first. There is no call that returns
    // every topic, so a new caller cannot reintroduce a fetch whose cost grows with everything
    // the space has ever had. The cursor is where the last page
    // ended, so reaching an old conversation costs what reaching a recent one costs.
    // Archived reads the same index below the archive cutoff, which nothing marks a topic for, and with
    // it those archived by hand (SetTopicArchivedAsync), as one list by last write — see ADR 0024. A
    // topic past the cutoff is told as archived by its age alone, whatever was done by hand: taking
    // the mark off would not bring it back.
    // A page holds only what the viewer may know exists, and is filled from below whatever it
    // passed over, so another person's private topics never cut a page short or end the list.
    // alsoSpaces are other slugs listed beside the space's own as one list by last write: the default
    // space's page carries the topics of spaces its household removed (SpaceListing). A filter narrows
    // the page to the list the viewer chose (TopicViewer.Lists), filling from below just the same.
    Task<TopicPage> GetTopicPageAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string? cursor, int pageSize, bool archived = false,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null);

    // By what a conversation is called and by what was said in it, over both ranges at once —
    // search is the way into the archive, so a cutoff has no business in it. Paged like any
    // other list of topics, and seen through the same viewer.
    Task<TopicPage> SearchTopicsAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string query, string? cursor, int pageSize,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null);

    // Every slug the household's topics are kept under, whichever agent's — the spaces it has and
    // those it removed that still hold topics.
    Task<IReadOnlyList<string>> SpacesHoldingTopicsAsync(string tenantId);

    // A whole topic, for one being made: written over one that is there, it would take back what the store learned
    // of it since the caller read it. One that is there is changed a field at a time, by the four below.
    Task SaveTopicAsync(TopicMetadata topic);
    Task DeleteTopicAsync(string tenantId, string agentId, long chatId, string topicId);

    // The side chats opened beside a topic (TopicMetadata.SideOf), whoever's they are, in the order they were opened.
    // No list, archive or search holds one. Deleting the topic leaves them: whoever deletes it deletes them first.
    Task<IReadOnlyList<TopicMetadata>> GetSideChatsAsync(string tenantId, string agentId, string topicId);

    // Its name, and whether its household's people see it. No writes to the conversation either: a rename must not
    // push the purge horizon back, or search returns a topic whose transcript expired months before its record.
    // Both answer the topic as it now stands, null for one that is gone.
    Task<TopicMetadata?> SetTopicNameAsync(string tenantId, string agentId, long chatId, string topicId, string name);
    Task<TopicMetadata?> SetTopicSharedAsync(string tenantId, string agentId, long chatId, string topicId, bool shared);

    // Archives a topic before its age would, or takes that back; whatever is next written to it takes
    // it back too. Not a write itself: its last write, and so its place among the archived rows and
    // when it is purged, stay. Answers the topic as it now stands, null for one that is gone.
    Task<TopicMetadata?> SetTopicArchivedAsync(
        string tenantId, string agentId, long chatId, string topicId, bool archived);

    // Sets or clears the model and effort picked for the conversation. Not a write to it either: its
    // order and purge stay. Answers the topic as it now stands, null for one that is gone.
    Task<TopicMetadata?> SetTopicConfigAsync(
        string tenantId, string agentId, long chatId, string topicId, AgentConfigPatch? configPatch);

    // Moves the topic's read position up to what it currently holds. Asked of the store rather
    // than told by a caller, so a message that landed while the reader was reading is not
    // counted unread.
    Task MarkTopicReadAsync(string tenantId, string agentId, long chatId, string topicId, string userId);

    // The conversation as a reader sees it, which is the same history the agent restores read
    // through a projection. It lives here rather than beside the chat hub so there is one
    // implementation of the key scheme and not two kept in step by hand.
    Task<IReadOnlyList<ChatHistoryMessage>> GetHistoryAsync(string agentId, long chatId, long threadId);

    // The same with each reply's steps outlined (ChatHistoryMessage.StepsOutlined), and the steps of the
    // messages named, in full; a name the conversation does not hold is passed over.
    Task<IReadOnlyList<ChatHistoryMessage>> GetHistoryOutlineAsync(string agentId, long chatId, long threadId);

    Task<IReadOnlyList<EntrySteps>> GetStepsAsync(
        string agentId, long chatId, long threadId, IReadOnlyList<string> entryIds);

    // What the conversation's requests have cost and what it reads as now (IConversationUsages); null
    // for one no request has been counted for.
    Task<ConversationUsage?> GetUsageAsync(string agentId, long chatId, long threadId);

    Task<TopicMetadata?> GetTopicByChatIdAndThreadIdAsync(string agentId, long chatId, long threadId,
        CancellationToken ct = default);

    // The stored topic a caller already names. A writer holding a client's copy reads this first,
    // so counters the store learned while the browser wasn't looking are never written back stale.
    Task<TopicMetadata?> GetTopicAsync(string tenantId, string agentId, long chatId, string topicId);
}