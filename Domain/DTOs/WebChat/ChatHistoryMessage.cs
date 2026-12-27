using Domain.DTOs.Channel;
using JetBrains.Annotations;

namespace Domain.DTOs.WebChat;

// Attachments are projected alongside the text, and a message that carried only files has to
// survive the read: the transcript is a record of what was sent, not of what was typed.
[UsedImplicitly]
public record ChatHistoryMessage(
    string? MessageId,
    string Role,
    string Content,
    string? SenderId,
    DateTimeOffset? Timestamp,
    IReadOnlyList<AttachmentReference>? Attachments = null,

    // The name the message was sent under, beside SenderId's account: how somebody else reading a
    // shared topic is shown who wrote it.
    string? SenderName = null,

    // What a person was told instead of an answer, when their turn failed: drawn as the error it
    // was, with its retry.
    bool IsError = false,

    // The structured answer its turn asked for (ResponseFormat.Name), on the request an app composed and
    // on the answer it got: how the chat tells an app's request from a typed one, and reads the answer.
    string? ResponseFormat = null,

    // The message's name in its conversation (HistoryEntries), what a page rewrites or forks from.
    string? EntryId = null,

    // The message begins a place the conversation branched: which version of how many is shown, and the
    // slot to switch it by.
    MessageVersions? Versions = null,

    // Not a message: the line a slot with nothing shown is drawn as (a reroll stopped or failed), which
    // carries the slot's versions.
    bool NoReply = false,

    // The tools the turn this reply ends called, by their bare names: what running the message before
    // it again may do again.
    IReadOnlyList<string>? ToolsCalled = null,

    // The model a reply was written by, as its turn resolved it; none on a person's message.
    string? Model = null,

    // Where the turn was cut off (stopped, or out of room), which Continue picks up: its reply, or the
    // person's own message when nothing of the turn was kept (Continuation.CutOff).
    bool IsInterrupted = false,

    // The rest of the reply before it, after a Continue: drawn in that reply's bubble.
    bool ContinuesPrevious = false,

    // What its turn did on the way to these words — reasoning, and each tool call with its answer — and,
    // on a turn's last words, what it did after them (TranscriptSteps). None when it did nothing.
    IReadOnlyList<TurnStep>? Steps = null,
    IReadOnlyList<TurnStep>? StepsAfter = null,

    // The steps say only what a folded group draws: which calls, how each ended and what it showed, a thought
    // as a blank. The rest is read as the group is opened (EntrySteps).
    bool StepsOutlined = false,

    // The id its page sent a person's message under (TurnRequest.SentAs); none on one kept before it was.
    string? SentAs = null,

    // The places the conversation branched inside the reply, at one of its own steps (PutAsideAfterCall): beside
    // Versions, where the reply itself is one of several. A page from before draws none of them.
    IReadOnlyList<MessageVersions>? VersionsWithin = null);

public sealed record MessageVersions(string Slot, int Index, int Count);