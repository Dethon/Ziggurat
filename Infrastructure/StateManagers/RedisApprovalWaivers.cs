using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// One set per conversation, of the accounts that waived its approvals. It lives as long as a conversation
// nobody returns to does, from the last time it was given or answered a call, and goes with the conversation
// when that is deleted (RedisThreadStateStore.DeleteAsync).
public sealed class RedisApprovalWaivers(IConnectionMultiplexer redis, RetentionSettings retention) : IApprovalWaivers
{
    public static string KeyOf(string conversationId) => $"approvals-waived:{conversationId}";

    public async Task<bool> IsWaivedAsync(string conversationId, Account person, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        if (!await db.SetContainsAsync(KeyOf(conversationId), MemberOf(person)).WaitAsync(ct))
        {
            return false;
        }

        await db.KeyExpireAsync(KeyOf(conversationId), retention.PurgeHorizon, flags: CommandFlags.FireAndForget);
        return true;
    }

    public async Task SetAsync(string conversationId, Account person, bool waived, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        if (!waived)
        {
            await db.SetRemoveAsync(KeyOf(conversationId), MemberOf(person)).WaitAsync(ct);
            return;
        }

        var transaction = db.CreateTransaction();
        _ = transaction.SetAddAsync(KeyOf(conversationId), MemberOf(person));
        _ = transaction.KeyExpireAsync(KeyOf(conversationId), retention.PurgeHorizon);
        await transaction.ExecuteAsync().WaitAsync(ct);
    }

    private static string MemberOf(Account person) => $"{person.TenantId}:{person.UserId}";
}