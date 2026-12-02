using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Services;
using WebChat.Client.State;
using WebChat.Client.State.Space;

namespace Tests.Unit.WebChat.Client.Services;

public sealed class SessionRecoveryTests : IDisposable
{
    private readonly CallRecorder _calls = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly SpaceStore _spaceStore;
    private readonly FakeTopicService _topicService;
    private readonly FakePushSubscriptionService _pushService = new();
    private readonly SessionRecovery _recovery;

    public SessionRecoveryTests()
    {
        _spaceStore = new SpaceStore(_dispatcher);
        _topicService = new FakeTopicService(_calls).WithSpace("default").WithSpace("other", "Other", "#445566");

        _recovery = new SessionRecovery(_topicService, _pushService, _spaceStore, _dispatcher);
    }

    // The connection that came back is its person already — the hub took them from the proxy's
    // headers as it arrived — so recovery has nobody to name and asks for the space at once.
    [Fact]
    public async Task RecoverAsync_RejoinsTheSpaceAndResendsThePushSubscription()
    {
        _dispatcher.Dispatch(new SpaceValidated("other", "Other", "#445566"));
        _calls.Reset();

        await _recovery.RecoverAsync();

        _topicService.JoinedSpaces.ShouldBe(["other"]);
        _pushService.ResubscribeCalls.ShouldBe(1);
    }

    // A connection renewed while the page was still loading came back before the page knew its space: it
    // still showed the placeholder slug, which another household has no space by, and the hub refused the
    // join, leaving the page in no space at all. It joins what the page's first load would have.
    [Fact]
    public async Task RecoverAsync_BeforeThePageKnewItsSpace_JoinsTheHouseholdsFirst()
    {
        var elsewhere = new FakeTopicService(_calls).WithSpace("home", "Home", "#998877");
        var recovery = new SessionRecovery(elsewhere, _pushService, _spaceStore, _dispatcher);

        await recovery.RecoverAsync();

        elsewhere.JoinedSpaces.ShouldBe(["home"]);
        _spaceStore.State.CurrentSlug.ShouldBe("home");
        _spaceStore.State.Named.ShouldBeTrue();
    }

    [Fact]
    public async Task RecoverAsync_DoesNotForceRefreshThePushChannel()
    {
        await _recovery.RecoverAsync();

        // A full resubscribe generates a new endpoint in Chrome and loses the space
        // memberships attached to the old one.
        _pushService.SubscribedVapidKey.ShouldBeNull();
        _pushService.ResubscribeCalls.ShouldBe(1);
    }

    [Fact]
    public async Task RecoverAsync_PushResubscribeFails_StillRejoinsTheSpace()
    {
        _pushService.ThrowOnResubscribe = new InvalidOperationException("push endpoint gone");

        await Should.NotThrowAsync(() => _recovery.RecoverAsync());

        _topicService.JoinedSpaces.ShouldBe(["default"]);
    }

    public void Dispose()
    {
        _spaceStore.Dispose();
    }
}