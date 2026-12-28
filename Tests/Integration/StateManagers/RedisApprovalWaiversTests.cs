using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Infrastructure.StateManagers;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.StateManagers;

[Trait("Category", "Integration")]
public class RedisApprovalWaiversTests(RedisFixture redisFixture) : IClassFixture<RedisFixture>
{
    private static readonly Account _fran = new("home", "fran");
    private static readonly Account _laura = new("home", "laura");
    private static readonly RetentionSettings _retention = new() { PurgeHorizon = TimeSpan.FromDays(30) };

    private readonly string _conversation = $"{Random.Shared.NextInt64(1, long.MaxValue)}:7";
    private readonly RedisApprovalWaivers _waivers = new(redisFixture.Connection, _retention);

    private Task<bool> IsWaivedAsync(string conversation, Account person) =>
        _waivers.IsWaivedAsync(conversation, person, CancellationToken.None);

    private Task SetAsync(Account person, bool waived) =>
        _waivers.SetAsync(_conversation, person, waived, CancellationToken.None);

    [Fact]
    public async Task AWaiver_IsItsPersonsInThatConversation_UntilTakenBack()
    {
        await SetAsync(_fran, waived: true);

        (await IsWaivedAsync(_conversation, _fran)).ShouldBeTrue();
        (await IsWaivedAsync(_conversation, _laura)).ShouldBeFalse();
        (await IsWaivedAsync(_conversation, _fran with { TenantId = "other" })).ShouldBeFalse();
        (await IsWaivedAsync(_conversation + "1", _fran)).ShouldBeFalse();

        await SetAsync(_laura, waived: true);
        await SetAsync(_fran, waived: false);

        (await IsWaivedAsync(_conversation, _fran)).ShouldBeFalse();
        (await IsWaivedAsync(_conversation, _laura)).ShouldBeTrue();
    }

    // Kept as long as a conversation is, from the last call it answered.
    [Fact]
    public async Task AWaiver_LivesAsLongAsItsConversationWould()
    {
        var db = redisFixture.Connection.GetDatabase();
        await SetAsync(_fran, waived: true);
        (await db.KeyTimeToLiveAsync(RedisApprovalWaivers.KeyOf(_conversation))).ShouldNotBeNull()
            .ShouldBeInRange(TimeSpan.FromDays(29), TimeSpan.FromDays(30));

        await db.KeyExpireAsync(RedisApprovalWaivers.KeyOf(_conversation), TimeSpan.FromMinutes(5));
        await IsWaivedAsync(_conversation, _fran);

        await Eventually.Until(
            async () => await db.KeyTimeToLiveAsync(RedisApprovalWaivers.KeyOf(_conversation)) > TimeSpan.FromDays(29),
            "the use of it to keep it");
    }

    // A clear empties the conversation the person is still in, and what they said of it stands.
    [Fact]
    public async Task DeletingTheConversation_DropsItsWaivers_AndClearingItDoesNot()
    {
        var store = new RedisThreadStateStore(redisFixture.Connection, _retention, TimeProvider.System);
        var key = new AgentKey(_conversation, "jonas");
        await SetAsync(_fran, waived: true);

        await store.ClearAsync(key);
        (await IsWaivedAsync(_conversation, _fran)).ShouldBeTrue();

        await store.DeleteAsync(key);
        (await IsWaivedAsync(_conversation, _fran)).ShouldBeFalse();
    }
}