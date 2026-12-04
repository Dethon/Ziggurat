using Domain.DTOs.WebChat;

namespace Infrastructure.StateManagers;

// Every key's shape. The history keys are AgentKey's; what sits beside a line is named after it.
public sealed partial class RedisThreadStateStore
{
    // Not a household id (those are hex), so no viewer is ever of it.
    public const string NoHousehold = "none";

    private const string HistoryPrefix = "agent-key:";

    // Beside a conversation's line, under the same name: the versions put aside at each slot, and the mark a
    // running turn holds (IThreadStateStore.MarkTurnInFlightAsync).
    public static string VersionsKey(string historyKey) => $"agent-versions:{Unprefixed(historyKey)}";

    public static string TurnInFlightKey(string historyKey) => $"agent-turn:{Unprefixed(historyKey)}";

    private static string Unprefixed(string historyKey) =>
        historyKey.StartsWith(HistoryPrefix, StringComparison.Ordinal) ? historyKey[HistoryPrefix.Length..] : historyKey;

    public static string HouseholdOf(TopicMetadata topic) => topic.TenantId ?? NoHousehold;

    // A conversation's pointer's value: who holds it.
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

    // Beside the space's ordering and scored the same: the topics archived by hand, each topic in one of the
    // two. Not a score moved below the cutoff, which a rename would put back, the purge trim take early and a
    // changed horizon undo; nor a mark in the one ordering, where a page of the archive would cost every
    // recent topic of the space.
    public static string ArchivedByHandKey(string household, string agentId, string spaceSlug)
    {
        return $"topics-archived@{household}:{agentId}:{spaceSlug}";
    }

    public static string SearchDocumentKey(string household, string agentId, long chatId, string topicId) =>
        TopicSearchDocuments.DocumentKey(household, agentId, chatId, topicId);

    public const string SearchIndexName = TopicSearchDocuments.IndexName;

    private static string IndexMember(TopicMetadata topic)
    {
        return TopicIndexMember.Compose(topic.ChatId, topic.TopicId);
    }

    // Shared with the search documents, so a topic sorts identically in the index and in a search's results.
    internal static double LastWriteScore(TopicMetadata topic)
    {
        return topic.LastWriteAt.ToUnixTimeMilliseconds();
    }
}