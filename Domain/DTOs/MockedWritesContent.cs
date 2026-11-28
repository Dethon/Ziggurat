using Domain.Apps;
using Microsoft.Extensions.AI;

namespace Domain.DTOs;

// The writes a check's ask made nowhere since the last such update (CheckTurn), sent to its channel as
// ReplyContentType.MockedWrites. Made by the conversation group past the agent's run, so no history keeps one.
public sealed class MockedWritesContent(IReadOnlyList<AppAskWrite> writes) : AIContent
{
    public IReadOnlyList<AppAskWrite> Writes { get; } = writes;
}