using Domain.DTOs.Channel;
using Domain.DTOs.Voice;

namespace Domain.DTOs.WebChat;

public enum TopicChangeType
{
    Created,
    Updated,
    Deleted
}

public record TopicChangedNotification(
    TopicChangeType ChangeType,
    string TopicId,
    TopicMetadata? Topic = null,
    string? SpaceSlug = null);

// Starting is the only thing a server in this repo pushes about a stream, so the push says
// exactly that instead of carrying a change type with one value. A stream ending is a
// client-side fact: the chunk loop finishing, the stop button, or a topic being deleted.
// Stream: which of the topic's streams it is (SendReceipt.Stream).
public record StreamStartedNotification(
    string TopicId,
    string? SpaceSlug = null,
    long? Stream = null);

// A fork: the new topic, and the words of the message it was forked from, handed back to the composer.
public record ForkedTopic(TopicMetadata Topic, string? ComposerText);

// A side chat as it was opened, and the files of the main chat's composer that went into it, under its own names.
public record StartedSideChat(TopicMetadata Topic, IReadOnlyList<AttachmentReference> Files);

// A person rewrote the conversation — deleted, edited, rerolled, switched a version — so every page on
// it reads its history again. Gone: what the messages no longer in it were sent under and what the provider called them,
// for a page that has not read yet what the history does. A hub from before does not say.
public record HistoryChangedNotification(
    string TopicId,
    string? SpaceSlug = null,
    IReadOnlyList<string>? Gone = null);

// What a stop cut is in the conversation's history now: the stream ended as the stop was pressed, before the agent had
// kept any of it, so each page on it reads the history again. A page from before does not hear it, and asks a few times.
public record StopSettledNotification(
    string TopicId,
    string? SpaceSlug = null);

// An approval asked in a topic no reply streams in here, whose card would come on the stream: this server started
// again under the turn, or the reply was stopped on this side alone. Told to whoever may see the topic. A page from
// before does not hear it, and reads the card when it next takes the topic up.
public record ApprovalAskedNotification(
    string TopicId,
    ToolApprovalRequestMessage Request,
    string? SpaceSlug = null);

// Taking the prompt off every browser showing it is the whole of this push. What an approval let
// through is written into the topic's stream, which is the one route a tool call travels by.
// AnsweredElsewhere: the question was answered on another of its asker's channels, so a card still
// showing it says so instead of vanishing. TopicId is empty for a question offered to a person
// rather than asked in a topic.
public record ApprovalResolvedNotification(
    string TopicId,
    string ApprovalId,
    string? SpaceSlug = null,
    bool AnsweredElsewhere = false);

// This person waived the conversation's approvals, or took it back (IApprovalWaivers): told to every page they have
// open and to nobody else's, since it is theirs alone in a shared conversation too.
public record ApprovalsWaivedNotification(string TopicId, bool Waived);

// The model's question waits in a topic: told to whoever may see the topic, on its page or not, so the
// topic's row is marked while they are in another one. A page asks for every one still waiting as it
// connects (GetWaitingQuestions), since one asked while it was away told it nothing.
public record QuestionWaitingNotification(
    string TopicId,
    QuestionAskedMessage Asked,
    string? SpaceSlug = null);

// The model's question is over — answered, or its turn stopped or its topic deleted — so every page
// showing its card takes it down. The question and its answer stay in the transcript as the call that
// asked it.
public record QuestionResolvedNotification(
    string TopicId,
    string QuestionId,
    string? SpaceSlug = null);

// A question another channel asked — nabu aloud, Telegram — offered to its asker on every chat
// client they have open, wherever they are. TopicId is the topic over the conversation it is about,
// when this server holds one.
public record ApprovalOfferedNotification(
    ToolApprovalRequestMessage Request,
    string? TopicId = null);

// An alert ringing for this person, shown insistently on every chat client they have open until they
// dismiss it on one of them, or it ends elsewhere.
public record AlertOfferedNotification(
    string AlertId,
    string Text,
    AnnounceKind Kind = AnnounceKind.Timer);

// The alert ended — dismissed here or on another of the person's channels, or rung out — so every
// client showing it takes it down.
public record AlertSettledNotification(
    string AlertId,
    bool Dismissed);

// The agent registered its agents again. It carries no list: every household is shown its own agents,
// so a client asks for its own (ChatHub.GetAgents) rather than being sent the home's.
public record AgentsUpdatedNotification;

// The household's people changed (a role, "sees all conversations", a member disabled): what this
// connection may see was read off its assertion as it opened, so the page opens a fresh one.
public record AccessChangedNotification;
// A person's message waiting for the running turn to end, as every page on the topic shows it: whose
// it is, so a page labels other people's and offers its own person theirs, and what it carries.
public record QueuedMessageItem(
    string Id,
    string Content,
    int FileCount,
    string SenderId,
    string SenderName,
    DateTimeOffset QueuedAt);

// A queued message handed back to its sender — taken back to be edited — as they queued it: its words,
// its files as the upload store holds them, and the model and effort it was sent with.
// CorrelationId is the sending page's own id for it, so a page that drew it as sent takes it off again. RetryOf is the
// failed message it says again (TurnRequest.RetryOf), which it still does from the composer.
public record ReturnedMessage(
    string Id,
    string Content,
    IReadOnlyList<AttachmentReference> Attachments,
    AgentConfigPatch? ConfigPatch,
    string? CorrelationId = null,
    string? RetryOf = null);

// A topic's queue changed. The whole queue, in the order it will run, so a page replaces what it
// showed; Revision orders two pushes sent close together, since they may arrive the other way round.
// RunningFor is the account (user id) the stream's running turn acts for — their own turn, or a fire of
// theirs that opened the stream — the one person a page offers Steer now to; none while a turn acting for
// nobody runs, or a queued one is about to start. Steering is what was
// steered into the running turn and is not drawn yet, apart from Items so a page from before, which knows
// only Items, never offers to edit or remove a message that has left the queue.
public record QueueChangedNotification(
    string TopicId,
    IReadOnlyList<QueuedMessageItem> Items,
    long Revision,
    string? SpaceSlug = null,
    string? RunningFor = null,
    IReadOnlyList<QueuedMessageItem>? Steering = null);
// A stop handed back messages this person queued on a topic: a page showing it takes them
// (ChatHub.TakeReturned) into its composer; any other finds them when the topic is next opened.
// CorrelationIds are the sending pages' ids for them, so whichever page drew one as sent takes it off,
// whether or not that page is the one to take the words.
// Unshared: the topic stopped being shared with this person, so these are no longer taken from it but
// from the hub by person (ChatHub.TakeUnshared), into whatever composer is on screen.
public record QueueReturnedNotification(
    string TopicId, string? SpaceSlug = null, IReadOnlyList<string>? CorrelationIds = null, bool Unshared = false);