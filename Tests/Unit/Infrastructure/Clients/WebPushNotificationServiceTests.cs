using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Infrastructure.Clients.Push;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure.Clients;

// A push names a topic, so who it reaches is who may know of it: the space for a topic the
// household shares, one person's devices for a private one.
public sealed class WebPushNotificationServiceTests
{
    private readonly Mock<IPushSubscriptionStore> _store = new();
    private readonly List<string> _reached = [];
    private readonly List<string> _payloads = [];
    private readonly List<TimeSpan?> _heldFor = [];
    private readonly WebPushNotificationService _sut;
    private static readonly PushNotice _notice = new("Plum jam", "The agent has finished responding", "/default");

    public WebPushNotificationServiceTests()
    {
        _store.Setup(s => s.GetBySpaceAsync("home", "default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                ("fran", new PushSubscriptionDto("https://push.example/fran-phone", "k", "a")),
                ("laura", new PushSubscriptionDto("https://push.example/laura-phone", "k", "a")),
                ("fran", new PushSubscriptionDto("https://push.example/fran-laptop", "k", "a"))
            ]);
        var sender = new Mock<IPushMessageSender>();
        sender.Setup(s => s.SendAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()))
            .Callback((string endpoint, string _, string _, string payload, TimeSpan? heldFor, CancellationToken _) =>
            {
                _reached.Add(endpoint);
                _payloads.Add(payload);
                _heldFor.Add(heldFor);
            })
            .Returns(Task.CompletedTask);
        _sut = new WebPushNotificationService(_store.Object, sender.Object, NullLogger<WebPushNotificationService>.Instance);
    }

    [Fact]
    public async Task APersonsPush_ReachesTheirDevicesInTheSpaceAndNobodyElses()
    {
        await _sut.SendToPersonAsync(new Account("home", "fran"), "default", _notice);

        _reached.ShouldBe(["https://push.example/fran-phone", "https://push.example/fran-laptop"]);
    }

    // What is about the person and no space: whichever space each phone was added from, and once each.
    [Fact]
    public async Task APushAboutAPerson_ReachesEveryPhoneTheyHave_AndNamesNoSpace()
    {
        _store.Setup(s => s.GetByPersonAsync("fran", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new PushSubscriptionDto("https://push.example/fran-phone", "k", "a"),
                new PushSubscriptionDto("https://push.example/fran-garden-tablet", "k", "a")
            ]);

        await _sut.SendToEveryPhoneAsync(new Account("home", "fran"), _notice);

        _reached.ShouldBe(["https://push.example/fran-phone", "https://push.example/fran-garden-tablet"]);
        JsonDocument.Parse(_payloads[0]).RootElement.GetProperty("spaceSlug").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    // A push service that does not answer holds up its own phone alone.
    [Fact]
    public async Task APhoneWhosePushHangs_HoldsUpNoOther()
    {
        var sender = new Mock<IPushMessageSender>();
        sender.Setup(s => s.SendAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string endpoint, string _, string _, string _, TimeSpan? _, CancellationToken _) =>
            {
                _reached.Add(endpoint);
                return endpoint.EndsWith("fran-phone") ? Task.Delay(Timeout.Infinite) : Task.CompletedTask;
            });
        var sut = new WebPushNotificationService(_store.Object, sender.Object, NullLogger<WebPushNotificationService>.Instance);

        _ = sut.SendToSpaceAsync("home", "default", _notice);

        await Eventually.Until(() => _reached.Count == 3, "every phone to be told");
    }

    // The phone takes a finished reply's notification away once its conversation is read anywhere, and
    // leaves an ask's waiting for its answer: the push says which it is.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APush_SaysWhetherItTellsOfAFinishedReply(bool reply)
    {
        var notice = new PushNotice("Plum jam", "Two jars set", "/default", new PushTopic("jonas", "topic 7", "side 9"), reply);

        await _sut.SendToPersonAsync(new Account("home", "laura"), "default", notice);

        var payload = JsonDocument.Parse(_payloads.ShouldHaveSingleItem()).RootElement;
        payload.GetProperty("topicId").GetString().ShouldBe("topic 7");
        payload.GetProperty("sideTopicId").GetString().ShouldBe("side 9");
        payload.GetProperty("reply").GetBoolean().ShouldBe(reply);
    }

    // What is worth hearing only for a while goes with its while, and what keeps goes with none.
    [Fact]
    public async Task APush_IsHeldForAPhoneOutOfReachOnlyAsLongAsItsNoticeSays()
    {
        var laura = new Account("home", "laura");

        await _sut.SendToPersonAsync(laura, "default", _notice with { HeldFor = TimeSpan.FromMinutes(2) });
        await _sut.SendToPersonAsync(laura, "default", _notice);

        _heldFor.ShouldBe([TimeSpan.FromMinutes(2), null]);
    }

    [Fact]
    public async Task ASpacesPush_ReachesEveryoneInIt()
    {
        await _sut.SendToSpaceAsync("home", "default", _notice);

        _reached.Count.ShouldBe(3);
    }

    // A phone is subscribed by a signed-in session, and hears nothing once that session ends — signed
    // out from the account page (a lost phone), or its person disabled: it is dropped. One whose
    // session could not be asked about just now is told nothing either, and kept, as is one of a suspended household.
    [Fact]
    public async Task APhoneWhoseSessionEnded_IsDropped_AndOneThatCouldNotBeAskedOrIsSuspended_IsSkipped()
    {
        _store.Setup(s => s.GetBySpaceAsync("home", "default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                ("fran", new PushSubscriptionDto("https://push.example/fran-phone", "k", "a") { SessionId = "lost" }),
                ("fran", new PushSubscriptionDto("https://push.example/fran-laptop", "k", "a") { SessionId = "live" }),
                ("laura", new PushSubscriptionDto("https://push.example/laura-phone", "k", "a") { SessionId = "unknown" }),
                ("marta", new PushSubscriptionDto("https://push.example/marta-phone", "k", "a") { SessionId = "suspended" })
            ]);
        var sessions = new Mock<ISessionAccounts>();
        sessions.Setup(s => s.SessionAsync("fran", "lost", It.IsAny<CancellationToken>())).ReturnsAsync(new SessionStanding.Ended());
        sessions.Setup(s => s.SessionAsync("fran", "live", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionStanding.Live(new ResolvedAccount(new Account("home", "fran"), "Fran", "assertion")));
        sessions.Setup(s => s.SessionAsync("marta", "suspended", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionStanding.Suspended(new ResolvedAccount(new Account("home", "marta"), "Marta", "assertion")));
        sessions.Setup(s => s.SessionAsync("laura", "unknown", It.IsAny<CancellationToken>()))
            .ThrowsAsync(AccountsAway.Failure());
        var sender = new Mock<IPushMessageSender>();
        sender.Setup(s => s.SendAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()))
            .Callback((string endpoint, string _, string _, string _, TimeSpan? _, CancellationToken _) => _reached.Add(endpoint))
            .Returns(Task.CompletedTask);
        var sut = new WebPushNotificationService(
            _store.Object, sender.Object, NullLogger<WebPushNotificationService>.Instance, sessions.Object);

        await sut.SendToSpaceAsync("home", "default", _notice);

        _reached.ShouldBe(["https://push.example/fran-laptop"]);
        _store.Verify(s => s.RemoveUnchangedAsync(
            "fran", new PushSubscriptionDto("https://push.example/fran-phone", "k", "a") { SessionId = "lost" },
            It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.RemoveUnchangedAsync(
            It.IsIn("laura", "marta"), It.IsAny<PushSubscriptionDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}