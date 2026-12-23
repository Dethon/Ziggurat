using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// A thought the line took with it was streamed as it was thought, so whoever puts the reply together holds it.
// The model is asked again without it, and what it thinks then was joined to it: thoughts beside each other are
// one until a seal ends them, so the first one's id went back under the second one's seal, which OpenAI refuses on
// every request that carries it. So a lost thought is ended with a seal of our own, and what it ends is never sent
// or kept.
internal static class LostThought
{
    // No seal of a provider's, which are base64.
    private const string Seal = "(lost with its connection)";

    public static ChatResponseUpdate EndOf(string? messageId) =>
        new(ChatRole.Assistant, [new TextReasoningContent("") { ProtectedData = Seal }]) { MessageId = messageId };

    public static IReadOnlyList<ChatMessage> LeftOut(IEnumerable<ChatMessage> messages) =>
        [.. messages.SelectMany(message => message.Contents.Any(IsEnd) ? WithoutLost(message) : [message])];

    // Whether anything of the reply is said here: thoughts between two such are lost or kept together.
    public static bool IsSaid(AIContent content) =>
        content is FunctionCallContent || (content is TextContent word && !string.IsNullOrWhiteSpace(word.Text));

    private static bool IsEnd(AIContent content) => content is TextReasoningContent { ProtectedData: Seal };

    // Nothing at all where the line took all there was of the message.
    private static IEnumerable<ChatMessage> WithoutLost(ChatMessage message)
    {
        List<AIContent> kept =
        [
            .. message.Contents.Where((content, at) => content is not TextReasoningContent
                                                       || !message.Contents.Skip(at).TakeWhile(c => !IsSaid(c)).Any(IsEnd))
        ];
        if (kept.Count == 0)
        {
            return [];
        }

        var left = message.Clone();
        left.Contents = kept;
        return [left];
    }
}