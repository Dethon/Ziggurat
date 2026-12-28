using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Channel;

namespace Tests.Unit.Domain;

internal sealed class InMemoryApprovalWaivers : IApprovalWaivers
{
    private readonly ConcurrentDictionary<(string, Account), byte> _kept = new();

    // The store cannot be asked.
    public bool Away { get; set; }

    public IReadOnlyList<(string ConversationId, Account Person)> Kept => [.. _kept.Keys];

    public Task<bool> IsWaivedAsync(string conversationId, Account person, CancellationToken ct) =>
        Away
            ? Task.FromException<bool>(new TimeoutException("the store is away"))
            : Task.FromResult(_kept.ContainsKey((conversationId, person)));

    public Task SetAsync(string conversationId, Account person, bool waived, CancellationToken ct)
    {
        if (Away)
        {
            return Task.FromException(new TimeoutException("the store is away"));
        }

        _ = waived ? _kept.TryAdd((conversationId, person), 0) : _kept.TryRemove((conversationId, person), out _);
        return Task.CompletedTask;
    }
}