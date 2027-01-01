using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

[PublicAPI]
public static class ChannelProtocol
{
    public const string MessageNotification = "notifications/channel/message";
    public const string CancelNotification = "notifications/channel/cancel";
    public const string SendReplyTool = "send_reply";
    public const string RequestApprovalTool = "request_approval";
    public const string CreateConversationTool = "create_conversation";
    public const string RegisterAgentsTool = "register_agents";
    public const string ReceiveTool = "channel_receive";

    // How the agent reaches an attachment's bytes: by naming a reference, never by mounting where
    // they rest — a store of the channel's own on SignalR, Telegram's own hold on the file there
    // (ADR 0022). Hidden from the model like every other channel-protocol tool: one store serves
    // every conversation, so a visible mount would be a read over everyone else's files (ADR 0021).
    public const string FetchAttachmentTool = "fetch_attachment";

    // The other direction, and only for a review copy: the review host keeps its own copy of an
    // attachment another channel holds, under the same reference id, so the history the two share
    // names a file the host can show (ADR 0046). The agent hands the bytes over because it is the
    // one party connected to both channels; the message and the history still carry references.
    public const string StoreAttachmentTool = "store_attachment";

    // A file the turn shows its person (file_show), sent into the conversation by a channel that keeps no
    // copies to draw: Telegram alone advertises it, the chat client is handed a copy by store_attachment
    // and told of it on the answer's step. Hidden from the model like every other channel-protocol tool.
    public const string SendFileTool = "send_file";

    // An approval is its asker's, answered wherever they are (ApprovalRelay). The question is asked
    // where the turn's delivery anchors (request_approval, carrying the question's own id) and
    // offered to the asking account on every channel that can reach a person wherever they are; the
    // first answer wins and every other channel is told it was answered elsewhere. Hidden from the
    // model like every other channel-protocol tool, and offered only by a channel with a person to
    // reach: a dual-role server answers no offer, which is how it is never asked one.
    public const string OfferApprovalTool = "offer_approval";
    public const string SettleApprovalTool = "settle_approval";

    // The model's own question for the turn's person, asked where the turn's delivery anchors and
    // answered with a QuestionAnswer. Advertised only by a channel a person can answer in words on (the
    // chat client, Telegram); hidden from the model like every other channel-protocol tool, which asks
    // through its own tool (AskPersonTool).
    public const string AskQuestionTool = "ask_question";

    // One call of a tool the asking page carries out itself (PageTool), waited on until the page has answered.
    // Advertised by the apps server alone, the one channel with a page behind a turn; hidden from the model like
    // every other channel-protocol tool, which calls the page's tool by its own name.
    public const string CallPageToolTool = "call_page_tool";

    // An insistent alert for one person — one no satellite can ring, or can say the words of — rung on every
    // channel that can show one (AlertRelay): offered there, and settled everywhere on the first
    // dismissal. offer_alert is advertised only by a channel with a person to reach (the chat
    // client, Telegram); settle_alert also by the server that raised the alert, so it stops holding
    // it as ringing. Hidden from the model like every other channel-protocol tool.
    public const string OfferAlertTool = "offer_alert";
    public const string SettleAlertTool = "settle_alert";

    // A stop's end: what it cut is in the conversation's history now, or never will be (IChannelConnection.SettleStopAsync).
    // Advertised by the chat client alone, whose pages read the history then. Hidden from the model like every
    // other channel-protocol tool.
    public const string SettleStopTool = "settle_stop";

    // What a channel answers an offered alert with when the person dismissed it there. Anything else
    // — no_answer above, a refusal of the call — is not a dismissal and ends nothing.
    public const string AlertDismissed = "dismissed";

    // What a channel answers an approval with when nobody answered it there: the question could not
    // be shown (no live session, no satellite), the person could not be reached, or it was answered
    // somewhere else first. It is not a refusal — a refusal is the person's, or the asking channel's
    // own time-out — so it never ends a question another channel may still be showing.
    public const string NoAnswer = "no_answer";

    // How long a channel_receive call may be held open server-side before returning an empty
    // batch. Verified safe: a 45s hold completes on the SDK's default client timeout, and no
    // reverse proxy sits between the agent and a channel server (ChannelEndpoints are
    // container-to-container; Caddy only fronts the browser-facing /hubs/* route).
    public const int DefaultReceiveWaitMs = 30_000;

    // The agent pump's retry backoff ceiling after a failed channel_receive call
    // (McpChannelConnection reads it from here). Part of the liveness contract:
    // ChannelInbox's freshness window is sized from this plus DefaultReceiveWaitMs, so a poll held
    // open in full and then delayed by one worst-case backoff still counts as live.
    public const int MaxReceiveRetryBackoffMs = 30_000;

    // _meta key under which the agent's MCP tool wrapper attaches the current turn's
    // ConversationContext to every tools/call; dual-role servers read it for routing.
    // Vendor-prefixed on purpose: the 2026-07-28 spec reserves any _meta prefix whose second
    // label is "mcp" or "modelcontextprotocol" and asks everyone else for a reverse-DNS label
    // ending in "/". A bare key would share the namespace of progressToken and traceparent,
    // where a later spec revision is free to claim it out from under us.
    public const string ConversationContextMetaKey = "com.herfluffness/conversationContext";

    // _meta key under which every tools/call the agent makes carries its call token for the one
    // server it is sent to: who the call acts for, signed by the agent. A server acts for whoever the
    // token names and for nobody the conversation context above merely claims.
    public const string CallTokenMetaKey = "com.herfluffness/callToken";

    // _meta key under which a call that creates or rewrites something a later turn will act on — a
    // schedule, a watch, a login handoff — carries the agent's delegation for it, minted for that
    // call as the person the call acts for. The server stores it with the object and hands it back
    // with the fire; a write that carries none leaves the object nobody's.
    public const string DelegationMetaKey = "com.herfluffness/delegation";

    // The agent's own: where the code that makes a write says what it delegates (kind, id, digest),
    // for the signing transport to sign as whoever the call acts for. Never leaves the agent — the
    // transport removes it from every call it sends.
    public const string DelegateMetaKey = "com.herfluffness/delegate";

    // _meta key under which a call its person was asked about each time carries what they were shown and said yes to
    // (FsPreviewResult.Agrees). The agent's to write alone: nothing a model says reaches a call's _meta.
    public const string AgreedMetaKey = "com.herfluffness/agreed";

    // The two tools a server that keeps delegations answers the agent's operator commands with
    // (IDelegationStore): listed and replaced, never seen by a model.
    public const string ListDelegationsTool = "delegations_list";
    public const string ReplaceDelegationTool = "delegations_replace";

    // The two tools a server that keeps something of each conversation answers the agent's sweep
    // with (IKeptConversations): which it keeps anything of, and the end of one that is gone. Never
    // seen by a model.
    public const string ListKeptConversationsTool = "conversations_kept_list";
    public const string DropConversationTool = "conversations_drop";

    // Sender attributed to channel/message notifications the system originates on a user's
    // behalf rather than the user themselves — e.g. the /cancel command and download-completion
    // alerts. Keeps these off the initiating user's identity (memory scoping, attribution).
    public const string SystemSender = "system";

    // The agent's channel connections identify themselves as "channel-<channelId>", and derive
    // their ChannelInbox subscriber id from the same string. It is the subscriber id that decides
    // delivery now: every channel_receive poll carries it as an argument, so a client's declared
    // identity no longer selects who receives anything, and dual-role servers no longer filter
    // tool sessions out of the fan-out — there is nothing to filter, one inbox serves the channel.
    public const string ChannelClientNamePrefix = "channel-";

    // A TypeInfoResolver is mandatory: the MCP SDK's SendNotificationAsync calls
    // JsonSerializerOptions.MakeReadOnly() on these options, which throws if no resolver is set.
    // Without it, channel emitters silently failed to deliver channel/message notifications.
    public static JsonSerializerOptions SerializerOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new JsonStringEnumConverter() }
    };

    public static IReadOnlyDictionary<string, object?> ToArguments<T>(T value)
    {
        using var document = JsonSerializer.SerializeToDocument(value, SerializerOptions);
        return document.RootElement
            .EnumerateObject()
            .ToDictionary(property => property.Name, property => (object?)property.Value.Clone());
    }

    public static T? Deserialize<T>(JsonElement element) => element.Deserialize<T>(SerializerOptions);

    // An approval's answer as a channel spelled it. Underscores are the Telegram keyboard's spelling
    // of the same words, and "denied" its word for a refusal; anything else unreadable is a refusal,
    // so a channel's reason for one ("rejected: …") still reads as one.
    public static ToolApprovalResult? ParseApprovalAnswer(string? text) =>
        string.IsNullOrWhiteSpace(text) || text == NoAnswer
            ? null
            : Enum.TryParse<ToolApprovalResult>(text.Replace("_", ""), ignoreCase: true, out var parsed)
                ? parsed
                : ToolApprovalResult.Rejected;
}