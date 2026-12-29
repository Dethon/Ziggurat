using System.Text.Json.Serialization;
using Domain.DTOs.Channel;

namespace Domain.DTOs.WebChat;

public record TopicMetadata(
    string TopicId,
    long ChatId,
    long ThreadId,
    string AgentId,
    string Name,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastMessageAt,
    string SpaceSlug = SpaceConfig.DefaultSlug,

    // What the row shows under the name, written on the same path that stamps the last-write
    // time. A row costs no history read to draw.
    string? LastMessageSnippet = null,

    // How many messages the topic holds, and how many its reader has seen. Unread is the
    // difference, so a badge costs no history read either — which is what a stored message id
    // could never give, because finding one in a Redis list means walking the list. ReadPosition
    // is the reader's as handed to them (ReadFor); as stored it is the one position the topic had
    // for everybody before each person kept their own, and stands for whoever has none.
    long MessageCount = 0,
    long ReadPosition = 0,

    // Whose topic this is: the account it belongs to and that account's household. Absent on a
    // voice guest's topic and on one from before topics had owners, and a topic nobody owns is
    // everyone's in its space (TopicViewer).
    string? OwnerId = null,
    string? TenantId = null,

    // The owner's to set and clear, and no one else's: the household sees it in its space too.
    bool Shared = false,

    // The name the owner went by when the topic began, so a shared row can say who started it
    // without asking anyone. A label, never a key.
    string? OwnerName = null,

    // How far each person read it, by account id: one person's devices share a position, and another
    // member reading a shared topic clears nothing for them (Carlos read the reply and Ana was shown
    // nothing unread, while the topic held one position for all).
    IReadOnlyDictionary<string, long>? ReadBy = null,

    // A topic over a conversation another channel goes on showing — a review copy, a voice
    // conversation — so it is forked, never rewritten (TopicMirrors).
    bool Mirrored = false,

    // Somebody archived it before its age would have. Cleared by the next write to it, with nothing
    // else asked to; a topic archived by its age alone carries nothing (ADR 0024).
    bool ArchivedByHand = false,

    // The model and reasoning effort picked for this conversation, sent with each of its turns; null
    // or a half left null is the agent's own. Whoever may continue the topic may change it.
    AgentConfigPatch? ConfigPatch = null,

    // Where each person put it in their own list, by account id (TopicPlace); nobody who never moved it is here.
    // Rank is the reader's as handed to them (ReadFor), and never stored.
    IReadOnlyDictionary<string, string>? RankBy = null,
    string? Rank = null,

    // The conversation a side chat was opened beside; null on every other topic.
    SideChatOf? SideOf = null)
{
    // The topic as this person reads it: their own position, or the one from before for whoever has none, and
    // where they put it.
    public TopicMetadata ReadFor(string? userId) =>
        userId is null
            ? this
            : this with
            {
                ReadPosition = ReadBy is not null && ReadBy.TryGetValue(userId, out var own) ? own : ReadPosition,
                Rank = RankBy?.GetValueOrDefault(userId)
            };

    // Where it stands in its reader's list.
    [JsonIgnore]
    public TopicPlace Place => new(Rank ?? TopicPlace.RankOf(CreatedAt), TopicId);

    // Only its owner and whoever sees all of the household's conversations may know it exists.
    [JsonIgnore]
    public bool IsPrivate => OwnerId is not null && !Shared;

    // When the conversation was last written to: the index's sort score, which is what archives it, the
    // search index's score and the row's timestamp all read this. The ordinary list is in Place's order.
    public DateTimeOffset LastWriteAt => LastMessageAt ?? CreatedAt;
}