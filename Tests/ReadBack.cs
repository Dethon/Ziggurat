using System.Text.Json;
using Domain.Conversations;
using Microsoft.Extensions.AI;

namespace Tests;

// A conversation as its history hands it back, for a test that needs no Redis: written and read by the
// store's own serializer.
internal static class ReadBack
{
    public static List<ChatMessage> Of(IEnumerable<ChatMessage> messages) =>
        [.. messages.Select(m => JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(m, ConversationJson.Options), ConversationJson.Options)!)];
}