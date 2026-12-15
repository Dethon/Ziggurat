using Domain.Agents;
using Domain.Conversations;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// One client per agent, two hosts behind it. A turn goes to the Lemonade chat host when the
// model it resolved to carries the host's prefix, and to OpenRouter otherwise — through exactly
// the path it goes through today. The decision reads the turn's own options, so a concurrent turn
// on the other host has nothing shared to overwrite.
public sealed class HostRoutingChatClient(IChatClient openRouter, IChatClient lemonade) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        For(options).GetResponseAsync(messages, options, cancellationToken);

    // The box's client neither reads a conversation through a summary nor keeps one, so a summary asked on
    // one of its models is answered here: handed on, "/compact" would be words for the model to answer.
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var line = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        return For(options) == lemonade && line.LastOrDefault(m => m.Role == ChatRole.User)?.IsCompaction() == true
            ? new[] { new ChatResponseUpdate(ChatRole.Assistant, CompactionAnswers.NotOnThisModel) { FinishReason = ChatFinishReason.Stop } }
                .ToAsyncEnumerable()
            : For(options).GetStreamingResponseAsync(line, options, cancellationToken);
    }

    // Anything asked of the client — metadata, the served route — is answered by the OpenRouter
    // side, which is the one every existing caller was built against.
    public object? GetService(Type serviceType, object? key = null) =>
        serviceType.IsInstanceOfType(this) ? this : openRouter.GetService(serviceType, key);

    public void Dispose()
    {
        openRouter.Dispose();
        lemonade.Dispose();
    }

    private IChatClient For(ChatOptions? options) =>
        LemonadeModelId.IsLemonade(options?.ModelId) ? lemonade : openRouter;
}