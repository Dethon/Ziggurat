using System.Net;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Infrastructure.Clients.Push;
using Infrastructure.StateManagers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A push asks whether a phone's session lives, and then asks its push service, before it drops the phone.
// Its person may sign in on it again in either wait: what is dropped is what was asked about, over the real
// store.
public sealed class WebPushRemovalTests(RedisFixture fixture) : IClassFixture<RedisFixture>
{
    private static readonly PushNotice _notice = new("Plum jam", "The agent has finished responding", "/default");

    private readonly RedisPushSubscriptionStore _store = new(fixture.Connection);
    private readonly Account _her = new($"home{Guid.NewGuid():N}", $"user-{Guid.NewGuid():N}");
    private readonly PushSubscriptionDto _phone =
        new($"https://push.example/{Guid.NewGuid():N}", "key", "auth") { SessionId = "signed-out" };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task APhoneSignedInOnAgainWhileItIsAskedAbout_IsKept_AndOtherwiseDropped(bool gone, bool again)
    {
        await _store.SaveAsync(_her, _phone);
        var now = _phone with { SessionId = "signed-in-again" };
        Func<Task> meanwhile = again ? () => _store.SaveAsync(_her, now) : () => Task.CompletedTask;

        await Pushing(gone, meanwhile).SendToPersonAsync(_her, "default", _notice);

        (await _store.GetByPersonAsync(_her.UserId)).ShouldBe(again ? [now] : []);
        (await _store.GetBySpaceAsync(_her.TenantId, "default")).ShouldBe(again ? [(_her.UserId, now)] : []);
    }

    // gone: the session lives and the push service no longer has the phone; otherwise the session is over.
    private WebPushNotificationService Pushing(bool gone, Func<Task> meanwhile)
    {
        var sessions = new Mock<ISessionAccounts>();
        sessions.Setup(s => s.SessionAsync(_her.UserId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async Task<SessionStanding> () =>
            {
                if (gone)
                {
                    return new SessionStanding.Live(new ResolvedAccount(_her, "Her", "assertion"));
                }

                await meanwhile();
                return new SessionStanding.Ended();
            });
        var sender = new Mock<IPushMessageSender>();
        sender.Setup(s => s.SendAsync(
                _phone.Endpoint, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await meanwhile();
                throw new WebPushSendException("gone", HttpStatusCode.Gone);
            });
        return new WebPushNotificationService(
            _store, sender.Object, NullLogger<WebPushNotificationService>.Instance, sessions.Object);
    }
}