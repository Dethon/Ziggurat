using System.Text.Json.Serialization;
using Domain.Security.Signing;
using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// ConfigPatchModel is the model the turn asked for, as its config patch named it and before any
// host has been chosen — the same reading the recall hook and the skill preload take. It rides
// here so that a server answering one of the turn's calls can see the turn was addressed to the
// local box (a `lemonade/` id) and send nothing about it to a hosted judge.
//
// OriginKind is what raised the turn when nobody sent it — a schedule, a watch, a login wake — and
// null for a person's own message, so a server can refuse what only a person present may start (a
// login handoff). Optional, so a sender from before it reads as a person's turn.
//
// Principal is who the turn acts for, as the channel that vouched for them. UserId alone cannot
// say that on a fire: a schedule's userId is whatever its JSON said and its origin is where it
// delivers, so a server that acts as a person reads the principal and nothing else.
//
// Identity is who the turn acts for as the agent verified it when the turn arrived — the person or
// the household's guest its assertion named, or the person a fire's delegation named, out of the
// token's envelope — and what the agent signs every one of the turn's calls as, however long the turn
// runs. Null on a turn nothing verified (a fire no delegation stands behind, a download), which acts
// for nobody. It rides the _meta beside the rest, and a server never believes it there: CallTurn
// answers the call token's in its place.
//
// OutsideATurn says the call is no turn's: a built app's page reading or writing as its viewer
// (OutsideATurnOf), which belongs to no conversation and answers on no channel. Said by the agent
// alone, where it builds the caller, and stated rather than read off the conversation id, so nothing
// tells it from an app turn's call by a spelling. What it decides: such a call may leave something a
// later turn acts on, which an app turn's call may not (DelegatedWrites.MayBeLeftBy), and a watch it
// writes naming no delivery names none, so its fire goes where the delivery default says (AnswersAt).
// Optional and false when missing, so a sender from before it reads as a turn.
//
// WorkspaceOf is the conversation whose sandbox workspace this one works in, where that is not its
// own: a fire is a conversation minted for it, and works where the turn that wrote its schedule or
// watch did, as its verified delegation says (Delegation.Workspace); a side chat works in the main chat's, as
// its topic says (TopicMetadata.SideOf). Null everywhere else. Read through Workspace, never alone.
[PublicAPI]
public record ConversationContext(
    string AgentId,
    string ConversationId,
    string UserId,
    ReplyTarget Origin,
    string? ConfigPatchModel = null,
    MessageOriginKind? OriginKind = null,
    Principal? Principal = null,
    IdentityClaims? Identity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool OutsideATurn = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ConversationRef? WorkspaceOf = null)
{
    // The conversation whose workspace this one's files and commands are in: its own, the one a
    // fire was written in, or a side chat's main chat. What a delegation signed from here names, so a schedule or watch a fire
    // rewrites keeps the workspace it had rather than moving to that fire's own conversation.
    [JsonIgnore]
    public ConversationRef Workspace => WorkspaceOf ?? new ConversationRef(AgentId, ConversationId);

    // What a call outside a turn names as its conversation: a server scoping state by conversation
    // keeps such a call's apart from every turn's. Never what says the call is outside one.
    public const string NoConversation = "outside-a-conversation";

    // Where a write naming no delivery answers: the turn's own origin, and nowhere for a call no turn
    // makes, whose Origin is only the channel its person was vouched on.
    [JsonIgnore]
    public ReplyTarget? AnswersAt => OutsideATurn ? null : Origin;

    // A call no turn makes, as `person`, for `agentId`'s mounts: a built app's page, read or written
    // through its building agent as its viewer.
    public static ConversationContext OutsideATurnOf(string agentId, IdentityClaims person) =>
        new(agentId, NoConversation, person.Subject, new ReplyTarget(person.ChannelId, null),
            Principal: person.Principal, Identity: person, OutsideATurn: true);

    // Where the approval client puts the conversation a call serves on that call's own arguments,
    // beside ToolPermission's: a tool acting outside the turn reads who it acts for from there.
    public static readonly object ContextKey = typeof(ConversationContext);
}