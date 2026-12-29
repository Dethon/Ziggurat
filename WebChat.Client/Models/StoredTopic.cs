using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace WebChat.Client.Models;

public class StoredTopic
{
    public string TopicId { get; set; } = "";
    public long ChatId { get; set; }
    public long ThreadId { get; set; }
    public string AgentId { get; set; } = "";
    public string Name { get; set; } = "New Chat";
    public DateTime CreatedAt { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public string SpaceSlug { get; set; } = SpaceConfig.DefaultSlug;

    // When the conversation was last written to: what a row's timestamp shows, and what the archive and a
    // search are ordered by, the same reading the server's index sorts on.
    public DateTime LastWriteAt => LastMessageAt ?? CreatedAt;

    // Where this page's person put it in their list (TopicMetadata.RankBy), or null where they never moved it.
    public string? Rank { get; set; }

    // Where it stands in the ordinary list, by the server's own rule (TopicMetadata.Place).
    public TopicPlace Place => ToMetadata().Place;

    // Both supplied by the server. Unread is the difference, so a badge is drawn without the
    // client holding a single one of the topic's messages.
    public long MessageCount { get; set; }
    public long ReadPosition { get; set; }

    public int UnreadCount => (int)Math.Max(0, MessageCount - ReadPosition);

    // What the row shows under the name. Supplied by the server, so a row is drawn without the
    // client holding that conversation's history.
    public string? LastMessageSnippet { get; set; }

    // Whose the topic is and whether the household sees it, as the server holds them: the share
    // toggle shows on the owner's own topics, and a shared row of someone else's says who began it.
    public string? OwnerId { get; set; }
    public string? TenantId { get; set; }
    public bool Shared { get; set; }
    public string? OwnerName { get; set; }

    // The hub's rule for renaming, archiving or deleting (TopicViewer.MayRenameOrDelete), for a row this viewer
    // already sees: the owner's alone, and anyone's who sees a topic nobody owns. A control drawn
    // where the hub refuses would do nothing at all.
    public bool MayRenameOrDelete(string? viewerId) => OwnerId is null || OwnerId == viewerId;

    // The hub's rule for writing in it (TopicViewer.MayContinue), for a row this viewer already sees:
    // the owner's, a shared one's for the household, one nobody owns for whoever sees it. Seeing all
    // conversations is reading them, so another person's private topic is read-only.
    public bool MayContinue(string? viewerId) => OwnerId is null || OwnerId == viewerId || Shared;

    // Another channel goes on showing the conversation (TopicMetadata.Mirrored).
    public bool Mirrored { get; set; }

    // The hub's rule for rewriting it (ChatHub.RewritableAsync, TopicMirrors): continuing it, over its own
    // conversation, which no other channel goes on showing. A voice topic from before the mark is told
    // only by its messages, which the hub reads and this page does not, so the hub refuses that one.
    public bool MayRewrite(string? viewerId) =>
        MayContinue(viewerId)
        && !Mirrored
        && ConversationIdGenerator.CreateFor(TopicId) == new ConversationIdentity(ChatId, ThreadId);

    // Somebody archived it and nothing has been written to it since (TopicMetadata.ArchivedByHand): it
    // can be taken back. One archived by its age alone comes back only by being written to.
    public bool ArchivedByHand { get; set; }

    // The model and effort picked for this conversation (TopicMetadata.ConfigPatch); null is the agent's own.
    public AgentConfigPatch? ConfigPatch { get; set; }

    // True while the name is a stand-in, given before anything had been typed: the file's own for a
    // conversation started by one, a side chat's for one opened with nothing to ask. The first message
    // with text takes the name over. Not part of the metadata, so it never survives a reload — by then the
    // conversation has its real name and messages of its own.
    public bool NameIsAStandIn { get; set; }

    // The conversation this one was opened beside, for a side chat: it is kept under it and listed nowhere else.
    public SideChatOf? SideOf { get; set; }

    // A copy carrying a new read position, so the row clears its badge without waiting on the
    // round trip that makes it true on the server.
    public StoredTopic WithReadPosition(long readPosition) =>
        FromMetadata(ToMetadata() with { ReadPosition = readPosition });

    // A copy on another pick, drawn before the hub's answer so the next send already carries it.
    public StoredTopic WithConfigPatch(AgentConfigPatch? configPatch) =>
        FromMetadata(ToMetadata() with { ConfigPatch = configPatch });

    // A copy standing somewhere else in the list, drawn there before the hub's answer.
    public StoredTopic WithRank(string? rank) => FromMetadata(ToMetadata() with { Rank = rank });

    public static StoredTopic FromMetadata(TopicMetadata metadata)
    {
        return new StoredTopic
        {
            TopicId = metadata.TopicId,
            ChatId = metadata.ChatId,
            ThreadId = metadata.ThreadId,
            AgentId = metadata.AgentId,
            Name = metadata.Name,
            CreatedAt = metadata.CreatedAt.UtcDateTime,
            LastMessageAt = metadata.LastMessageAt?.UtcDateTime,
            SpaceSlug = metadata.SpaceSlug,
            LastMessageSnippet = metadata.LastMessageSnippet,
            MessageCount = metadata.MessageCount,
            ReadPosition = metadata.ReadPosition,
            OwnerId = metadata.OwnerId,
            TenantId = metadata.TenantId,
            Shared = metadata.Shared,
            OwnerName = metadata.OwnerName,
            Mirrored = metadata.Mirrored,
            ArchivedByHand = metadata.ArchivedByHand,
            ConfigPatch = metadata.ConfigPatch,
            Rank = metadata.Rank,
            SideOf = metadata.SideOf
        };
    }

    public TopicMetadata ToMetadata()
    {
        return new TopicMetadata(
            TopicId,
            ChatId,
            ThreadId,
            AgentId,
            Name,
            new DateTimeOffset(CreatedAt, TimeSpan.Zero),
            LastMessageAt.HasValue ? new DateTimeOffset(LastMessageAt.Value, TimeSpan.Zero) : null,
            SpaceSlug,
            LastMessageSnippet,
            MessageCount,
            ReadPosition,
            OwnerId,
            TenantId,
            Shared,
            OwnerName,
            Mirrored: Mirrored,
            ArchivedByHand: ArchivedByHand,
            ConfigPatch: ConfigPatch,
            Rank: Rank,
            SideOf: SideOf);
    }
}