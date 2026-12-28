using Domain.DTOs.Channel;

namespace Domain.Contracts;

// Who waived the approvals of a conversation: a person's word that the agent need not ask them before a
// call there, the exec screen's questions included, until they take it back (user's decision, 2026-12-28).
// It is each person's own: in a shared conversation it covers the turns acting for whoever gave it and
// nobody else's. Browsing a site logged in as them is asked about whatever they waived.
//
// Every channel writes and reads the one store, by the conversation's id alone: a conversation is the same
// one whichever agent answers it, and a chat's bot may not know which that is.
public interface IApprovalWaivers
{
    Task<bool> IsWaivedAsync(string conversationId, Account person, CancellationToken ct);

    Task SetAsync(string conversationId, Account person, bool waived, CancellationToken ct);
}