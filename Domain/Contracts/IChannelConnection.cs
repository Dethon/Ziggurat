using Domain.DTOs;
using Domain.DTOs.Channel;
using JetBrains.Annotations;

namespace Domain.Contracts;

[PublicAPI]
public interface IChannelConnection : IHouseholdChannel
{
    // Attach-only channels (declared per endpoint in config) cannot own a conversation:
    // their create_conversation hands back the id it is given instead of persisting a
    // topic, so delivery fan-out must never let them anchor the shared conversation id.
    bool AttachOnly { get; }

    // The review host (declared per endpoint in config, WebChat in the shipped one): where a
    // conversation goes when the channel that sent its message asks for a review copy. It attaches
    // to that conversation as a later target of the fan-out, never as the first (ADR 0046).
    bool HostsReviewCopies { get; }

    // Whether the channel shows the model's reasoning (declared per endpoint in config; voice speaks
    // none). One that shows none is sent none: every reply is awaited before the next update is
    // pulled, so a reasoning delta it would only drop is a round trip its answer waits behind.
    bool ShowsReasoning { get; }

    // Whether the channel is sent a reply's tool calls (declared per endpoint in config), the only way it
    // hears of one it is not asked about. Off unless declared: a channel server that does not know these
    // kinds of reply refuses the whole send_reply.
    bool ShowsToolCalls { get; }

    // Whether it is sent those calls' answers too, as the chat client is, which draws both. Telegram and
    // voice take a call alone, as the end of what the reply said before it, which goes out then.
    bool ShowsToolResults { get; }

    // Whether the channel's server is connected now. A fan-out mints the agent's own topic for an
    // attach-only target only while it is: a topic nothing will attach to is an empty one left in
    // somebody's sidebar.
    bool IsConnected { get; }

    // What the channel's calls go over, where it can drop and come back. None for a channel dialled at
    // a URL, or not connected.
    IChannelLink? Link => null;

    IAsyncEnumerable<ChannelMessage> Messages { get; }

    // The record rather than its fields spread out: it is already the wire shape every channel
    // server deserializes on the far side, so a new field is one edit here instead of a new
    // position in five argument lists.
    // Answered with what the channel says back (ReplyReceipt): which turns waiting here a stop handed
    // back, so the conversation's next turn is never one of them.
    Task<ReplyReceipt> SendReplyAsync(SendReplyParams reply, CancellationToken ct);

    // The question put where the turn asked it. Null is "nobody could be asked here" — no live
    // session to show it in, no satellite to speak it on, a channel that failed to put it — which
    // leaves it to wherever else it was offered; an answer, a refusal or a time-out is this
    // channel's to give and ends the question.
    Task<ToolApprovalResult?> AskApprovalAsync(ApprovalAsk ask, CancellationToken ct);

    // The same question offered to its asker somewhere other than where the turn asked it. Null is
    // "not offered here, or not answered here" — a channel that cannot reach that person, one that
    // offers nothing, and not connected alike — and never ends the question.
    Task<ToolApprovalResult?> OfferApprovalAsync(ApprovalAsk ask, CancellationToken ct);

    // The question was answered on another channel: whatever is still showing it here says so. A
    // no-op for a question this channel never showed, for a channel that shows nothing, and when not
    // connected.
    Task SettleApprovalAsync(string approvalId, ToolApprovalResult result, CancellationToken ct);

    // The model's question for the turn's person, put where the turn's delivery anchors and answered in
    // their own words. Null is "nobody answered here": a channel that asks no questions (voice, a
    // dual-role server), nobody it could show one to, or a wait it gave up.
    Task<string?> AskQuestionAsync(QuestionAsk ask, CancellationToken ct) => Task.FromResult<string?>(null);

    // A call of a tool the asking page carries out itself, answered with the text its model reads once the page has
    // answered. Asked of the apps channel alone, the one whose turns have a page behind them.
    Task<string> CallPageToolAsync(CallPageToolParams call, CancellationToken ct) =>
        throw new NotSupportedException($"No page is behind a turn of the channel '{ChannelId}'.");

    // An attachment's bytes, by naming its reference. Where they rest is never mounted, so this is
    // the only way in (ADR 0021). Null is "not connected", and also "the file could not be had":
    // both hydrate to a placeholder naming the file rather than failing the turn.
    //
    // The fetch is signed as the turn it is made for (its context's verified identity), as any of
    // that turn's calls is, because a channel that keeps a household's files hands them only to a
    // call acting for that household. Null is a fetch for no turn, signed as nobody.
    Task<byte[]?> FetchAttachmentAsync(string attachmentId, ConversationContext? turn, CancellationToken ct);

    // A copy of another channel's attachment kept on this one under the reference's own id, for a
    // review copy to show (ADR 0046). False is "not connected", "this channel keeps no copies" and
    // "it refused this one" alike: the review shows a placeholder for the file and nothing else
    // depends on it, so the caller only logs.
    Task<bool> StoreAttachmentAsync(
        string conversationId, AttachmentReference attachment, byte[] bytes, CancellationToken ct);

    // A file the turn shows its person, handed to a channel that draws no tool answers and so keeps no
    // copy to draw: it is sent into the conversation as the file it is (Telegram). False is "not
    // connected", "this channel sends no files" and "it refused this one" alike; the caller only logs.
    Task<bool> SendFileAsync(string conversationId, AttachmentReference file, byte[] bytes, CancellationToken ct) =>
        Task.FromResult(false);

    // Whether a file shown to the turn's person has anywhere to go here: kept as a copy where answers are
    // drawn, or sent as itself.
    Task<bool> TakesFilesAsync(CancellationToken ct) => Task.FromResult(ShowsToolCalls && ShowsToolResults);

    // A stop this channel sent is over: what it cut is in the conversation's history now, or never will be. Said to a
    // channel that keeps pages of its conversations, which read it then; a no-op everywhere else, and when not connected.
    Task SettleStopAsync(string conversationId, string? agentId, CancellationToken ct) => Task.CompletedTask;

    // The principal is the turn's, so a channel that keeps topics can say whose a minted one is —
    // the review host decides that from the turn, never the channel that asked (ADR 0046). `group`
    // says the conversation is several people's (ReviewCopy.Group), which the host decides from too. `turnKey` is what
    // the turn's replies will carry, for a channel that tells one turn's words from another's.
    Task<string?> CreateConversationAsync(
        string agentId,
        string topicName,
        string sender,
        string? initialPrompt,
        string? address,
        string? existingConversationId,
        Principal? principal,
        bool group,
        string? turnKey,
        CancellationToken ct);
}