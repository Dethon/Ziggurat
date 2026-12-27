using Domain.DTOs.Channel;
using Infrastructure.Agents;

namespace Infrastructure.Clients.Channels;

// A channel connection as its supervisor sees it. There is one verb, because driving a connection
// is one sequence and it belongs to the connection: a caller that could connect, register, check
// health and reconnect in some other order would be a caller that can get the order wrong.
//
// Being **not connected** — before the first connect, and for the whole of a reconnect — is a
// behaviour per member, and they differ because their callers differ
// (docs/adr/0011-not-connected-is-five-behaviours-and-stays-that-way.md):
//
// - SendReplyAsync and AskApprovalAsync throw. They are called by an agent mid-turn, which has
//   somewhere to report a failure. A reply is the one thing that a reconnect does not make not
//   connected at once: until it has connected again, or has taken too long to, replies go through
//   the client the failed check was made on, and one on its way there is let finish.
// - OfferApprovalAsync returns null and SettleApprovalAsync returns silently. An offer is the
//   question put beside the one the turn asked, so a channel that is down has merely not been
//   answered on; telling a channel it was answered elsewhere runs off the turn and can only log.
// - CreateConversationAsync returns null. DeliveryTargetResolver reads null as "this channel minted
//   nothing", which is also what an attach-only channel and a channel with no create_conversation
//   tool return; its job is to try the next target, and an exception would make it catch in order
//   to continue.
// - RegisterAgentsAsync returns silently and IsHealthyAsync returns false. Both are called by the
//   connection's own supervision, which reacts to the answer rather than to an exception.
// - FetchAttachmentAsync returns null and StoreAttachmentAsync false, the same answers as a file the
//   channel cannot hand over or will not keep: hydration turns the first into a placeholder, and a
//   review copy's background copy only logs the second (ADR 0046).
// - SettleStopAsync returns silently: a page not told reads the history when it next reads the conversation.
// - Messages yields forever. The agent's read loop awaits messages for the process lifetime, so a
//   reconnect is invisible to it; a completed sequence would end the loop.
// - Domain's IAlertChannel, which the same type implements, keeps the shape of the approval offer:
//   OfferAlertAsync is NotNow, SettleAlertAsync false, and Alerts, like Messages, yields forever.
//
// The first three of those members are on Domain's IChannelConnection, which the same type
// implements. Only the run verb is here, because it is the only one a supervisor calls.
public interface IMcpChannelConnection
{
    string ChannelId { get; }

    // Runs this connection for its lifetime: connect with retry, register the agent catalog, watch
    // health, and on a failed check reconnect with retry and re-register. Returns when ct is
    // cancelled, and does not throw for a link that is merely down.
    //
    // The catalog is a function rather than a list because it is not constant: attachment
    // capability is discovered from the model provider and refreshed hourly, so every registration
    // has to read what is true now rather than what was true when the host started.
    //
    // The endpoint carries what the connection presents and what carries it: a deployment server's
    // URL and credential, or one opening of a household server's tunnel. A run bound to a tunnel is
    // given a token that goes with the tunnel, and once a run returns the connection is not connected.
    Task RunAsync(McpServerEndpoint endpoint, Func<IReadOnlyList<AgentCatalogEntry>> catalog, CancellationToken ct);
}