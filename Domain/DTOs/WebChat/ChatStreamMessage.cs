using Domain.DTOs.Channel;

namespace Domain.DTOs.WebChat;

public record ChatStreamMessage
{
    public string? Content { get; init; }
    public string? Reasoning { get; init; }

    // The reply's tool calls and their answers under this message id, each folded by its call id
    // (ToolCallStep.Upsert): a call, then its answer under the same id. A page from before, which read a
    // ToolCalls text here instead, draws no calls.
    public IReadOnlyList<ToolCallStep>? Tools { get; init; }

    // A turn's end where it comes with no Error, once for each turn: an error says it too, for a page from before,
    // and the end follows it.
    public bool IsComplete { get; init; }

    // Part of the reply, or the end, of a turn a service started (a schedule, a watch). Such a turn may run beside a
    // person's on the same stream, where nothing else tells the words and the end of one from the other's.
    public bool AgentInitiated { get; init; }

    public string? Error { get; init; }
    public string? MessageId { get; init; }
    public ToolApprovalRequestMessage? ApprovalRequest { get; init; }

    // The model's question for the turn's person, and nothing else: no part of the reply, so never in
    // the stream's backlog (a page joining is handed what is still pending). It goes under the id of the
    // message the stream last wrote: a page from before, which does not know the kind, then reads it as
    // that message growing by nothing, where one under no id closed the bubble being written.
    public QuestionAskedMessage? Question { get; init; }
    public long SequenceNumber { get; init; }
    public UserMessageInfo? UserMessage { get; init; }
    public DateTimeOffset? Timestamp { get; init; }

    // Files sent with a user message. References only: the browser mints a download URL when the
    // transcript renders one.
    public IReadOnlyList<AttachmentReference>? Attachments { get; init; }

    // The error refuses the send whose wire carries it, as the hub queued it behind a reply the page had not
    // heard start: the message was never taken, so the page that drew it as sent takes it off again and
    // gives its words back. A page from before ignores it and draws the error as it always did.
    public bool RefusedSend { get; init; }
}