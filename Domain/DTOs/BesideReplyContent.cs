using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Domain.DTOs;

// Something said beside a turn's reply while the reply itself stands still, about one of its calls: what
// the worker that call runs is doing (WorkerActivityContent), or that the conversation was summarised
// after the round the call ended (ConversationCompactedContent). It reaches a page as a step under that
// call's id, in the kind a channel that shows calls already reads, and is never the reply's own content:
// its history keeps none, and a channel that shows no tool calls is sent none.
public abstract class BesideReplyContent(string callId) : AIContent
{
    // On a turn's ChatOptions: where that turn's reply takes what is said beside it.
    public const string OptionsKey = "BesideReplyFeed";

    public string CallId { get; } = callId;

    // Null where nothing reads a reply as it is written (a run that is not streamed).
    public static Action<AgentResponseUpdate>? FeedOf(ChatOptions? options) =>
        options?.AdditionalProperties?.GetValueOrDefault(OptionsKey) as Action<AgentResponseUpdate>;
}