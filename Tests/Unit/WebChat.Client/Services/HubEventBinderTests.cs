using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Services;
using WebChat.Client.State;
using WebChat.Client.State.Hub;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.Services;

public sealed class HubEventBinderTests : IDisposable
{
    private static readonly string[] _serverPushes =
    [
        "OnTopicChanged",
        "OnSideChatChanged",
        "OnStreamStarted",
        "OnApprovalAsked",
        "OnApprovalResolved",
        "OnApprovalOffered",
        "OnApprovalsWaived",
        "OnQuestionAsked",
        "OnQuestionResolved",
        "OnAlertOffered",
        "OnAlertSettled",
        "OnAgentsUpdated",
        "OnAccessChanged",
        "OnHistoryChanged",
        "OnStopSettled",
        "OnQueueChanged",
        "OnQueueReturned"
    ];

    private readonly Dispatcher _dispatcher = new();
    private readonly HubEventBinder _binder;

    public HubEventBinderTests()
    {

        var hubEventDispatcher = new HubEventDispatcher(_dispatcher, new UserIdentityStore(_dispatcher));

        _binder = new HubEventBinder(hubEventDispatcher);
    }

    [Fact]
    public void Bind_RegistersEveryServerPushAgainstTheConnectionItWasGiven()
    {
        var connection = new FakeHubConnection();
        var other = new FakeHubConnection();

        _binder.Bind(connection);

        connection.BoundWireNames.ShouldBe(_serverPushes, ignoreOrder: true);
        other.BoundWireNames.ShouldBeEmpty();
    }

    // Several are bound at once while they race to become the live one, and each is let go by itself.
    [Fact]
    public void DisposingABinding_ReleasesEveryRegistrationOfThatConnection_AndOfNoOther()
    {
        var connection = new FakeHubConnection();
        var other = new FakeHubConnection();
        var binding = _binder.Bind(connection);
        _binder.Bind(other);

        binding.Dispose();

        connection.BoundWireNames.ShouldBeEmpty();
        other.BoundWireNames.ShouldBe(_serverPushes, ignoreOrder: true);
    }

    [Fact]
    public void Bind_AfterAnEarlierBind_BindsAgainRatherThanSilentlyDoingNothing()
    {
        var first = new FakeHubConnection();
        var second = new FakeHubConnection();
        _binder.Bind(first);

        _binder.Bind(second);

        second.BoundWireNames.ShouldBe(_serverPushes, ignoreOrder: true);
    }

    // The push carries no agents (every household is shown its own); it is told on as an action, for
    // the effect that asks the hub again.
    [Fact]
    public void Bind_AgentsUpdatedPush_IsDispatched()
    {
        var connection = new FakeHubConnection();
        var told = 0;
        using var _ = _dispatcher.RegisterHandler<AgentsUpdated>(_ => told++);
        _binder.Bind(connection);

        connection.Raise("OnAgentsUpdated", new AgentsUpdatedNotification());

        told.ShouldBe(1);
    }

    // Told apart from a topic's own news for the pages from before side chats, which would list it.
    [Fact]
    public void OnSideChatChanged_IsNewsOfATopicLikeAnyOther()
    {
        var connection = new FakeHubConnection();
        string? told = null;
        using var _ = _dispatcher.RegisterHandler<AddTopic>(a => told = a.Topic.SideOf?.TopicId);
        _binder.Bind(connection);

        connection.Raise("OnSideChatChanged", new TopicChangedNotification(
            TopicChangeType.Created, "side-1", TestChat.SideChat("side-1", "main-1"), "default"));

        told.ShouldBe("main-1");
    }

    [Fact]
    public void OnHistoryChanged_IsDispatchedAsHistoryChangedForItsTopic()
    {
        var connection = new FakeHubConnection();
        string? told = null;
        using var _ = _dispatcher.RegisterHandler<HistoryChanged>(a => told = a.TopicId);
        _binder.Bind(connection);

        connection.Raise("OnHistoryChanged", new HistoryChangedNotification("t-1"));

        told.ShouldBe("t-1");
    }

    [Fact]
    public void OnStopSettled_IsDispatchedForItsTopic()
    {
        var connection = new FakeHubConnection();
        string? told = null;
        using var _ = _dispatcher.RegisterHandler<StopSettled>(a => told = a.TopicId);
        _binder.Bind(connection);

        connection.Raise("OnStopSettled", new StopSettledNotification("t-1"));

        told.ShouldBe("t-1");
    }

    [Fact]
    public void OnAccessChanged_IsDispatchedAsAccessChanged()
    {
        var connection = new FakeHubConnection();
        var told = 0;
        using var _ = _dispatcher.RegisterHandler<AccessChanged>(_ => told++);
        _binder.Bind(connection);

        connection.Raise("OnAccessChanged", new AccessChangedNotification());

        told.ShouldBe(1);
    }

    public void Dispose()
    {
    }
}