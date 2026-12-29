using Domain.Contracts;
using Domain.DTOs.FileSystem;

namespace Infrastructure.Agents.ChatClients;

// A side chat's: the pictures of the main chat's messages it reads rest under the main chat's conversation. Its own are
// written, and let go of, under its own.
internal sealed class BesideReadImageStore(IReadImageStore inner, string mainConversationId) : IReadImageStore
{
    public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct) =>
        inner.PutAsync(conversationId, callId, image, ct);

    public async Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
        await inner.GetAsync(conversationId, callId, ct) ?? await inner.GetAsync(mainConversationId, callId, ct);

    public Task DeleteAsync(string conversationId, string callId, CancellationToken ct) =>
        inner.DeleteAsync(conversationId, callId, ct);
}