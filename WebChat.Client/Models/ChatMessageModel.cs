using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using WebChat.Client.Components.Chat;

namespace WebChat.Client.Models;

public record ChatMessageModel
{
    public string Role { get; init; } = "user";
    public string Content { get; init; } = "";
    public string? Reasoning { get; init; }

    // The tool calls this message made, as they streamed: a call and, under the same id, its answer.
    public IReadOnlyList<ToolCallStep>? Tools { get; init; }

    // What its turn did before and after its words, as the history keeps it (ChatHistoryMessage.Steps).
    public IReadOnlyList<TurnStep>? Steps { get; init; }
    public IReadOnlyList<TurnStep>? StepsAfter { get; init; }

    // Those say only what a folded group draws (ChatHistoryMessage.StepsOutlined), and the rest of them could
    // not be read when their group was opened.
    public bool StepsOutlined { get; init; }
    public bool StepsUnread { get; init; }

    // A row of the page (TurnLayout): everything its reply did before its answer, and the key its group
    // is remembered by. Never set on a stored message.
    public IReadOnlyList<ActivityStep>? Activity { get; init; }
    public string? RunKey { get; init; }
    public bool IsError { get; init; }

    // The structured answer its turn asked for, by name (ChatHistoryMessage.ResponseFormat).
    public string? ResponseFormat { get; init; }

    public string? SenderId { get; init; }

    // The name the message was sent under, for a person the page cannot otherwise name.
    public string? SenderName { get; init; }
    public DateTimeOffset? Timestamp { get; init; }
    public string? MessageId { get; init; }

    // The message's name in its stored conversation (ChatHistoryMessage.EntryId): what a rewrite or a
    // fork names it by. None until the turn that wrote it was stored.
    public string? EntryId { get; init; }

    // The message's words are the history's, so they are all there: what a stream still brings of it (the
    // read came before the wire did) is on it already, and only what its calls did since is new.
    public bool IsKept { get; init; }

    // The message begins a place the conversation branched (ChatHistoryMessage.Versions).
    public MessageVersions? Versions { get; init; }

    // The places it branched inside the reply (ChatHistoryMessage.VersionsWithin).
    public IReadOnlyList<MessageVersions>? VersionsWithin { get; init; }

    // Not a message: a slot with nothing shown, drawn as a line carrying its versions.
    public bool NoReply { get; init; }

    // The tools the turn this reply ends called (ChatHistoryMessage.ToolsCalled).
    public IReadOnlyList<string>? ToolsCalled { get; init; }

    // The model a reply was written by (ChatHistoryMessage.Model).
    public string? Model { get; init; }

    // Where the turn was cut off (ChatHistoryMessage.IsInterrupted).
    public bool IsInterrupted { get; init; }

    // The rest of the reply before it, after a Continue (ChatHistoryMessage.ContinuesPrevious).
    public bool ContinuesPrevious { get; init; }

    // A person's message as the page that sent it named the send (UserMessageInfo.CorrelationId): the
    // stream's copy of a message is the one shown when the ids match. None for one loaded from history.
    public string? CorrelationId { get; init; }

    // References, never bytes: the browser mints a short-lived download URL when the transcript
    // renders one, so a reload costs the same whether or not files were sent.
    public IReadOnlyList<AttachmentReference>? Attachments { get; init; }

    // The message with more of it written: its words go on, and a call's answer folds into its call. Words that
    // are the history's are all there (IsKept).
    public ChatMessageModel Then(ChatMessageModel more) => this with
    {
        Content = IsKept ? Content : Content + more.Content,
        Reasoning = IsKept || string.IsNullOrEmpty(more.Reasoning) ? Reasoning : Reasoning + more.Reasoning,
        Tools = more.Tools is { Count: > 0 } calls ? ToolCallStep.Upsert(Tools, calls) : Tools,
        MessageId = more.MessageId ?? MessageId,
        Timestamp = more.Timestamp ?? Timestamp
    };

    // Whether there is anything to draw that was not there before: a message's end marker adds nothing.
    public bool SaysMoreThan(ChatMessageModel before) =>
        Content.Length > before.Content.Length
        || (Reasoning?.Length ?? 0) > (before.Reasoning?.Length ?? 0)
        || StreamSeen.ToolProgress(Tools) > StreamSeen.ToolProgress(before.Tools);

    // Blank lines a model wrote before a call are not words: the history keeps none of them, so a message
    // holding nothing else is one it will never name.
    public bool HasWords => !string.IsNullOrWhiteSpace(Content);

    public bool HasContent =>
        !string.IsNullOrEmpty(Content) ||
        Tools is { Count: > 0 } ||
        Steps is { Count: > 0 } ||
        StepsAfter is { Count: > 0 } ||
        !string.IsNullOrEmpty(Reasoning) ||
        Attachments is { Count: > 0 };
}