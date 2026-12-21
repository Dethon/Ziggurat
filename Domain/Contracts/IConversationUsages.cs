using Domain.DTOs;

namespace Domain.Contracts;

// Where what a conversation's requests cost is counted, under the key its history is kept by
// (IThreadStateStore): each request as it answers, so a page reading the conversation while its turn is
// at work is shown what it has cost up to the last round. It is the conversation's, gone when that is
// deleted or cleared. Read by conversation (IThreadStateStore.GetUsageAsync).
public interface IConversationUsages
{
    Task CountAsync(string history, RequestUsage request, CancellationToken ct);
}