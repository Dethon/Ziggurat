using Domain.DTOs.WebChat;

namespace Infrastructure.StateManagers;

public sealed partial class RedisThreadStateStore
{
    // A turn acting for nobody keeps its topic here; not hex, so no viewer lists or searches it.
    public const string NoHousehold = "none";

    private const string HistoryPrefix = "agent-key:";

    public static string VersionsKey(string historyKey) => $"agent-versions:{Unprefixed(historyKey)}";

    public static string TurnInFlightKey(string historyKey) => $"agent-turn:{Unprefixed(historyKey)}";

    public static string ClearedKey(string historyKey) => $"agent-cleared:{Unprefixed(historyKey)}";

    public static string DeletedKey(string historyKey) => $"agent-deleted:{Unprefixed(historyKey)}";

    // The runs a conversation's workers left (WorkerRunKey), each a history key of its own: what finds
    // them when the conversation is read, written, deleted or forked.
    public static string RunsKey(string historyKey) => $"agent-runs:{Unprefixed(historyKey)}";

    private static string Unprefixed(string historyKey) =>
        historyKey.StartsWith(HistoryPrefix, StringComparison.Ordinal) ? historyKey[HistoryPrefix.Length..] : historyKey;

    public static string HouseholdOf(TopicMetadata topic) => topic.TenantId ?? NoHousehold;

    // ConversationKey's value.
    public static string Holder(string household, string topicId) => $"{household}:{topicId}";

    public static string TopicKey(string household, string agentId, long chatId, string topicId)
    {
        return $"topic@{household}:{agentId}:{chatId}:{topicId}";
    }

    public static string ConversationKey(string agentId, long chatId, long threadId)
    {
        return $"topic-of:{agentId}:{chatId}:{threadId}";
    }

    public static string IndexKey(string household, string agentId, string spaceSlug)
    {
        return $"topics@{household}:{agentId}:{spaceSlug}";
    }

    // Its own ordering, each topic in one of the two: a score below the cutoff would be undone by a rename or
    // a changed horizon or trimmed early as purged; a mark in the one ordering would make an archive page
    // read every recent topic.
    public static string ArchivedByHandKey(string household, string agentId, string spaceSlug)
    {
        return $"topics-archived@{household}:{agentId}:{spaceSlug}";
    }

    // A topic's side chats, in place of the orderings: kept as long as the last of them written to.
    public static string SideChatsKey(string household, string agentId, string topicId) =>
        $"topic-sides@{household}:{agentId}:{topicId}";

    public static string SearchDocumentKey(string household, string agentId, long chatId, string topicId) =>
        TopicSearchDocuments.DocumentKey(household, agentId, chatId, topicId);

    public const string SearchIndexName = TopicSearchDocuments.IndexName;

    private static string IndexMember(TopicMetadata topic)
    {
        return TopicIndexMember.Compose(topic.ChatId, topic.TopicId);
    }

    // Also the search documents' sort key: a topic sorts the same in a page and in a search.
    internal static double LastWriteScore(TopicMetadata topic)
    {
        return topic.LastWriteAt.ToUnixTimeMilliseconds();
    }
}