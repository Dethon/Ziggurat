using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

[PublicAPI]
public record ChannelMessageNotification
{
    public required string ConversationId { get; init; }
    public required string Sender { get; init; }
    public required string Content { get; init; }
    public string? AgentId { get; init; }
    // The person an unprompted fire is on behalf of, when its author named one: a schedule's or a
    // watch's `userId`. Null for a message a person sent themselves — the sender is that person.
    public string? UserId { get; init; }
    // Who the turn acts for, as the channel that vouched for them (Principal): stamped by a channel
    // that knows the person's account on their own message (the chat client, from the proxy's session
    // check), and by a server that fires on somebody's behalf from the turn that set it going. Null on
    // a person's own message from a channel that knows no account yet, whose channel and sender are
    // the voucher. The agent believes neither: on a person's own message it keeps only the user id
    // (the account is the one the assertion below names), and on a fire it reads nothing of it (the
    // person is the one the delegation below names, or nobody).
    public Principal? Principal { get; init; }
    // The accounts service's signed word for who a person's own message is from, as the channel got
    // it when it learned the person — the session check's header, the resolution API's answer, the
    // household guest's — and carried here untouched. The agent believes this and not the principal:
    // it verifies it as the turn arrives and refuses a person's turn without one. A fire nobody sent
    // carries none.
    public string? Assertion { get; init; }
    // A built app's ask during `./check` carries this in place of an assertion: the agent's own call token
    // for the apps server, from the tool call that ran the check, naming its person (CheckCallVerifier).
    // Believed on an app turn from the deployment's `apps` channel alone, and never beside an assertion.
    public string? CheckCallToken { get; init; }
    // A fire's word for who it acts for: the delegation the agent signed when a person's turn wrote
    // the schedule, the watch or the login handoff raising it, with what that object does now. The
    // agent checks it as the fire arrives; a fire carrying none, or one that fails, acts for nobody.
    public FireDelegation? Delegation { get; init; }
    // What the server raising a fire reports beside it — what fired and how the home rendered a
    // watch's prompt, the one-time link a voice login puts in the chat client — which is that server's
    // word, never the instruction: Content is what the fire asks, the part a delegation covers, and
    // the agent frames this as a report beside it (FireReports). Null on everything else.
    public string? FireReport { get; init; }
    // The household a fire's object is kept under, as the server raising it says: a schedule's
    // TenantId. Believed only to refuse — a suspended household's fire starts nothing, whatever its
    // delegation says — never to act for anybody. Null on a person's own message, on a fire whose
    // server keeps no household (a watch: the home's Home Assistant, which cannot be suspended), and on
    // a download.
    public string? HouseholdId { get; init; }
    public IReadOnlyList<ReplyTarget>? ReplyTo { get; init; }
    public MessageOrigin? Origin { get; init; }
    // Optional originating room for room-aware prompts. Part of the shared channel protocol but
    // currently only populated by the voice channel; other channels leave it null.
    public string? Location { get; init; }
    // Optional originating voice satellite id. Like Location, part of the shared protocol but
    // currently only populated by the voice channel; other channels leave it null.
    public string? SatelliteId { get; init; }
    // Optional description of an alert (alarm/timer) the user dismissed just before speaking, e.g.
    // 'alarm "Take out the trash"'. Voice-only, like Location/SatelliteId; enables LLM-mediated snooze.
    public string? DismissedAlert { get; init; }
    // Optional per-message config override (model, reasoning effort). Part of the shared protocol
    // but currently only populated by the SignalR channel; other channels leave it null.
    public AgentConfigPatch? ConfigPatch { get; init; }
    // A reroll: the entry id of the person's message the conversation already ends on, which this turn
    // answers again. Populated by the SignalR channel alone.
    public string? RerunOf { get; init; }
    // Said again after it failed: the failed message's entry id, or the id it was sent under (SentAs) where the
    // page never read it back. Populated by the SignalR channel alone; any other's words are always new ones.
    public string? RetryOf { get; init; }
    // Continue: the turn asks the model to carry on a reply that was cut off, its message hidden.
    public bool Continuation { get; init; }
    // The person said this turn aloud and its answer is read aloud to them: the agent answers it
    // under the voice rules, in a conversation whose other turns stay written. Set by the SignalR
    // channel for WebChat's voice mode; a satellite's turn needs none, its whole channel is spoken.
    public bool Spoken { get; init; }
    // Steer now: the person asks for this turn to come in at the running turn's next tool boundary. It is
    // a turn and admitted like one; it also ends their own running turn once its tool calls return, and
    // is just the next turn otherwise. Set by the SignalR channel alone.
    public bool Steer { get; init; }
    // Optional structured-output request for this turn's final answer, beside the config patch and
    // like it honoured for this message only. Part of the shared protocol; populated by a channel
    // that parses the reply (Sugary), left null by every other.
    public ResponseFormat? ResponseFormat { get; init; }
    // A built app's ask: the app, its instructions and the servers its asks may use. Sent by the apps
    // server alone, and believed by the agent only on that server's own channel connection.
    public AppTurn? AppTurn { get; init; }
    // Optional request that the conversation also be shown on the deployment's review host
    // (WebChat), with this channel kept as the conversation's first target. Asked for by a channel
    // whose conversations are worth reading afterwards (Sugary, and Telegram on every turn); left
    // null by every other.
    public ReviewCopy? ReviewCopy { get; init; }
    // Optional key naming the turn this message opens, for a channel that has to recognise the
    // answer to it later. Voice sets it, and the chat hub on a steer (its queued id); every other
    // message leaves it null and the conversation group mints one.
    public string? TurnKey { get; init; }

    // The sending page's own id for a person's message, kept with it, so a page that drew it as sent knows it again in
    // the history from the same words said before. Populated by the SignalR channel alone.
    public string? SentAs { get; init; }

    // The message was sent in a side chat, and whether its sender still reads the main chat it was opened beside, which
    // is the hub's to say. Populated by the SignalR channel alone; the agent adds the rest (SideChatNote).
    public SideChatNote? SideChat { get; init; }

    // Files sent with this message, as references rather than bytes. Part of the shared protocol
    // and deliberately transport-neutral, which SignalR and Telegram both populate — one from an
    // upload store of its own, the other from Telegram's own hold on the file (ADR 0022).
    public IReadOnlyList<AttachmentReference>? Attachments { get; init; }

    public DateTimeOffset Timestamp { get; init; }
}