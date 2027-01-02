using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// The conversation a call is made in, as the tool loop holds it while the call runs: every message kept,
// every round of the running turn that is over, and the message the call itself is in. Whole, where the model may be sent less of it: the
// summary that stands for its start (CompactedConversation) and the cut at the model's window are both
// made on the copy that goes to the wire, below the loop. So a tool that gives the model back something
// it wrote reads it here, with no second record of it to keep in step with an edit, a reroll or a fork.
public sealed record ConversationSoFar(IEnumerable<ChatMessage> Messages, string CallId)
{
    public const string ContextKey = "ConversationSoFar";

    // Nothing, for a call made outside a tool loop.
    public static ConversationSoFar? Of(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(ContextKey, out var found) == true ? found as ConversationSoFar : null;

    // The calls the model wrote ahead of this one in the same message. None is answered yet where this one runs: a
    // message's answers are kept together, once all its calls have run.
    public IEnumerable<FunctionCallContent> AheadInTheMessage() =>
        Messages.LastOrDefault(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == CallId))?
            .Contents.OfType<FunctionCallContent>().TakeWhile(c => c.CallId != CallId) ?? [];
}