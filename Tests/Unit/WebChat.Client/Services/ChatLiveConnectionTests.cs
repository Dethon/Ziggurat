using System.Net;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR.Client;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Contracts;
using WebChat.Client.Services;
using WebChat.Client.State;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Hub;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.Services;

public sealed class ChatLiveConnectionTests : IDisposable
{
    private readonly ArmedClock _timeProvider = new();
    private readonly FakeHubConnectionFactory _factory = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly ConnectionStore _connectionStore;
    private readonly TopicsStore _topicsStore;
    private readonly HubEventBinder _binder;
    private readonly ChatLiveConnection _liveConnection;

    public ChatLiveConnectionTests()
    {
        _connectionStore = new ConnectionStore(_dispatcher);
        _topicsStore = new TopicsStore(_dispatcher);

        var hubEventDispatcher = new HubEventDispatcher(_dispatcher, new UserIdentityStore(_dispatcher));

        _binder = new HubEventBinder(hubEventDispatcher);
        _liveConnection = new ChatLiveConnection(
            _factory,
            _binder,
            new ConnectionEventDispatcher(_dispatcher),
            _timeProvider);
    }

    // The app opens on what the device kept, so a conversation is tapped and a message sent while the
    // first connection is still being made. Whoever then waits for the connection waits for that one:
    // tearing it down to build another made every such start a failed connect and a rebuild.
    [Fact]
    public async Task EnsureLiveAsync_WhileTheFirstConnectIsInFlight_WaitsForIt_AndBuildsNoOther()
    {
        var starting = new TaskCompletionSource();
        _factory.CreateBehavior = () => new FakeHubConnection { StartBehavior = _ => starting.Task };
        var connecting = _liveConnection.ConnectAsync();
        await Tests.Eventually.Until(() => _factory.Created.Count == 1, "the first connection to be started");

        var ensured = _liveConnection.EnsureLiveAsync();
        var triggered = _liveConnection.ReconnectIfNeededAsync();
        await Tests.Eventually.Settle();
        ensured.IsCompleted.ShouldBeFalse();

        starting.SetResult();
        await connecting;
        await triggered;

        (await ensured).ShouldBeTrue();
        _factory.Created.Count.ShouldBe(1);
        _connectionStore.State.Epoch.ShouldBe(1);
    }

    // The connection a caller waited for is live by the word of whoever just made it. Probing it as
    // well put a ping behind everything the first load had already asked — the hub answers one call at
    // a time — and a ping that waited past its timeout tore the new connection down in the middle of it.
    [Fact]
    public async Task EnsureLiveAsync_HavingWaitedForAConnect_TrustsItWithoutProbing()
    {
        var starting = new TaskCompletionSource();
        _factory.CreateBehavior = () => new FakeHubConnection { StartBehavior = _ => starting.Task };
        var connecting = _liveConnection.ConnectAsync();
        await Tests.Eventually.Until(() => _factory.Created.Count == 1, "the first connection to be started");
        var probes = 0;
        _factory.Created.Single().PingBehavior = _ =>
        {
            probes++;
            return Task.FromResult(true);
        };
        var ensured = _liveConnection.EnsureLiveAsync();
        await Tests.Eventually.Settle();

        starting.SetResult();
        await connecting;

        (await ensured).ShouldBeTrue();
        probes.ShouldBe(0);
    }

    [Fact]
    public async Task ReconnectIfNeededAsync_AfterRebuild_AServerPushStillReachesTheStore()
    {
        await _liveConnection.ConnectAsync();
        _factory.Created.Single().State = HubConnectionState.Reconnecting;

        await _liveConnection.ReconnectIfNeededAsync();
        _factory.Created.Last().Raise("OnTopicChanged", TopicCreated("topic-1"));

        _topicsStore.State.Topics.ShouldContain(topic => topic.TopicId == "topic-1");
    }

    [Fact]
    public async Task ReconnectIfNeededAsync_AfterRebuild_APushOnTheTornDownConnectionChangesNothing()
    {
        await _liveConnection.ConnectAsync();
        var tornDown = _factory.Created.Single();
        tornDown.State = HubConnectionState.Reconnecting;

        await _liveConnection.ReconnectIfNeededAsync();
        tornDown.Raise("OnTopicChanged", TopicCreated("topic-1"));

        _topicsStore.State.Topics.ShouldBeEmpty();
    }

    [Fact]
    public async Task DisposeAsync_AClosedCallbackOnTheDisposedConnection_LeavesTheStatusAlone()
    {
        await _liveConnection.ConnectAsync();
        var connection = _factory.Created.Single();

        await _liveConnection.DisposeAsync();
        await AdvanceUntilCompleteAsync(connection.RaiseClosedAsync(null));

        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
    }

    [Fact]
    public async Task ConnectAsync_TheLiveConnectionReconnects_TheStoreFollowsBothEvents()
    {
        await _liveConnection.ConnectAsync();
        var connection = _factory.Created.Single();

        await connection.RaiseReconnectingAsync(new IOException("transport dropped"));
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Reconnecting);

        await connection.RaiseReconnectedAsync("connection-2");

        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        _connectionStore.State.Epoch.ShouldBe(2);
    }

    // A connection torn down while its own reconnect was still in flight can still raise these
    // two. Left attached, a stale Reconnected advances the epoch — which is what session
    // recovery and catch-up are keyed on — over a transport that is already dead, and a stale
    // Reconnecting flips the UI over a live socket.
    [Fact]
    public async Task ReconnectIfNeededAsync_AfterRebuild_ReconnectEventsOnTheTornDownConnectionChangeNothing()
    {
        await _liveConnection.ConnectAsync();
        var tornDown = _factory.Created.Single();
        tornDown.State = HubConnectionState.Reconnecting;
        await _liveConnection.ReconnectIfNeededAsync();
        var epochAfterRebuild = _connectionStore.State.Epoch;

        await tornDown.RaiseReconnectingAsync(new IOException("stale"));
        await tornDown.RaiseReconnectedAsync("stale-connection");

        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        _connectionStore.State.Epoch.ShouldBe(epochAfterRebuild);
    }

    [Fact]
    public async Task ReconnectIfNeededAsync_StuckReconnectingConnection_IsReplacedAdvancingTheEpochWithoutADisconnectedStatus()
    {
        await _liveConnection.ConnectAsync();
        var stuck = _factory.Created.Single();
        var statuses = new List<ConnectionStatus>();
        using var subscription = _connectionStore.StateObservable.Subscribe(state => statuses.Add(state.Status));
        stuck.State = HubConnectionState.Reconnecting;

        await _liveConnection.ReconnectIfNeededAsync();

        stuck.Disposed.ShouldBeTrue();
        _factory.Created.Count.ShouldBe(2);
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        _connectionStore.State.Epoch.ShouldBe(2);
        statuses.ShouldNotContain(ConnectionStatus.Disconnected);
    }

    // Six round trips make a connection, so on a slow line one takes longer than a hung one is worth
    // waiting for, and nothing tells the two apart. Dropping the first to try again dropped every attempt
    // of a slow line before it could end: the page never came back. The first is left to end beside the next.
    [Fact]
    public async Task ReconnectIfNeededAsync_AnAttemptSlowerThanTheWaitForTheNext_IsLeftRunning_AndIsTheOneKept()
    {
        await _liveConnection.ConnectAsync();
        _factory.Created.Single().State = HubConnectionState.Reconnecting;
        var arriving = new TaskCompletionSource();
        var slow = new FakeHubConnection { StartBehavior = arriving.Task.WaitAsync };
        var beside = Hung();
        _factory.Enqueue(slow);
        _factory.Enqueue(beside);

        var reconnect = _liveConnection.ReconnectIfNeededAsync();
        await _timeProvider.AdvancePastAsync(_firstWait);
        await Tests.Eventually.Until(() => _factory.Created.Count == 3, "another attempt beside the slow one");
        slow.Disposed.ShouldBeFalse();
        arriving.SetResult();
        await reconnect;

        slow.State.ShouldBe(HubConnectionState.Connected);
        await Tests.Eventually.Until(() => beside.Disposed, "the attempt no longer needed to be let go");
        slow.Disposed.ShouldBeFalse();
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        _connectionStore.State.Epoch.ShouldBe(2);
        slow.Raise("OnTopicChanged", TopicCreated("topic-1"));
        _topicsStore.State.Topics.ShouldContain(topic => topic.TopicId == "topic-1");
    }

    // Right after a phone's resume the radio may not be up yet, and an attempt made then can hang on a dead
    // handshake for minutes: another is made without waiting for it to say so.
    [Fact]
    public async Task ReconnectIfNeededAsync_AHungAttempt_IsOvertakenByTheNext_AndLetGo()
    {
        await _liveConnection.ConnectAsync();
        _factory.Created.Single().State = HubConnectionState.Reconnecting;
        var hung = Hung();
        _factory.Enqueue(hung);

        var reconnect = _liveConnection.ReconnectIfNeededAsync();
        await _timeProvider.AdvancePastAsync(_firstWait);
        await reconnect;

        _factory.Created.Count.ShouldBe(3);
        await Tests.Eventually.Until(() => hung.Disposed, "the hung attempt to be let go");
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
    }

    [Fact]
    public async Task ReconnectIfNeededAsync_EveryAttemptHangs_LetsThemAllGo_AndKeepsTryingByItself()
    {
        await _liveConnection.ConnectAsync();
        _factory.Created.Single().State = HubConnectionState.Reconnecting;
        var hung = Enumerable.Range(0, 4).Select(_ => Hung()).ToList();
        hung.ForEach(_factory.Enqueue);

        var reconnect = _liveConnection.ReconnectIfNeededAsync();
        foreach (var number in Enumerable.Range(0, 4))
        {
            await _timeProvider.AdvancePastAsync(_firstWait * Math.Pow(2, number));
        }

        await reconnect;
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Disconnected);
        await Tests.Eventually.Until(() => hung.All(attempt => attempt.Disposed), "every attempt to be let go");

        await _timeProvider.AdvancePastAsync(TimeSpan.FromSeconds(1));
        await Tests.Eventually.Until(
            () => _connectionStore.State.Status == ConnectionStatus.Connected, "the page to come back by itself");
        _factory.Created.Count.ShouldBe(6);
    }

    // Its close was told before anybody listened, so no other word of it would come: announced as live, the
    // page sat Connected over nothing.
    [Fact]
    public async Task ReconnectIfNeededAsync_AConnectionLostAsItStarts_IsNotAnnouncedAsLive_AndAnotherIsMade()
    {
        await _liveConnection.ConnectAsync();
        _factory.Created.Single().State = HubConnectionState.Reconnecting;
        var lost = new FakeHubConnection { LostAsItStarts = true };
        _factory.Enqueue(lost);

        await _liveConnection.ReconnectIfNeededAsync();
        lost.Disposed.ShouldBeTrue();
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Disconnected);
        _connectionStore.State.Epoch.ShouldBe(1);
        await _timeProvider.AdvancePastAsync(TimeSpan.FromSeconds(1));

        await Tests.Eventually.Until(
            () => _connectionStore.State.Status == ConnectionStatus.Connected, "another connection to be made");
        _factory.Created.Count.ShouldBe(3);
    }

    // The page was closed while its attempts were still under way: none is left running for nobody.
    [Fact]
    public async Task DisposeAsync_WhileAttemptsAreUnderWay_LetsThemGo()
    {
        await _liveConnection.ConnectAsync();
        _factory.Created.Single().State = HubConnectionState.Reconnecting;
        var hung = Hung();
        _factory.Enqueue(hung);
        var reconnect = _liveConnection.ReconnectIfNeededAsync();
        await Tests.Eventually.Until(() => _factory.Created.Count == 2, "the attempt to be started");

        await _liveConnection.DisposeAsync();

        await Tests.Eventually.Until(() => reconnect.IsCompletedSuccessfully, "the reconnect to be over");
        await Tests.Eventually.Until(() => hung.Disposed, "the attempt to be let go");
        _factory.Created.Count.ShouldBe(2);
    }

    // A first connect that never reaches Connected used to leave the failed connection in
    // place, bound and with its handlers attached, and the next trigger found it non-null and
    // returned. Nothing then retried until the tab was re-foregrounded into a rebuild.
    [Fact]
    public async Task ConnectAsync_FirstConnectFails_TheNextTriggerConnectsFromScratch()
    {
        var failed = new FakeHubConnection
        {
            StartBehavior = _ => Task.FromException(new IOException("connection refused"))
        };
        _factory.Enqueue(failed);

        await Should.ThrowAsync<IOException>(() => _liveConnection.ConnectAsync());
        failed.Disposed.ShouldBeTrue();
        await _liveConnection.ConnectAsync();

        _factory.Created.Count.ShouldBe(2);
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
    }

    // A page thawed in the middle of its first connect, or opened where the radio is not up yet, waited on
    // that one attempt for as long as the browser did, and every trigger meanwhile left it to it.
    [Fact]
    public async Task ConnectAsync_TheFirstAttemptHangs_IsOvertakenByAnotherBesideIt()
    {
        var hung = Hung();
        _factory.Enqueue(hung);

        var connecting = _liveConnection.ConnectAsync();
        await _timeProvider.AdvancePastAsync(_firstWait);
        await connecting;

        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        _connectionStore.State.Epoch.ShouldBe(1);
        await Tests.Eventually.Until(() => hung.Disposed, "the hung attempt to be let go");
    }

    // Nothing else retries a first connect: the visibility and online triggers fire only when the
    // page is backgrounded or the network drops, and a page opened while the hub restarts has
    // neither happen to it. It keeps trying by itself until it is live.
    [Fact]
    public async Task ConnectAsync_FirstConnectFails_KeepsTryingByItselfUntilLive()
    {
        foreach (var _ in Enumerable.Range(0, 6))
        {
            _factory.Enqueue(new FakeHubConnection
            {
                StartBehavior = _ => Task.FromException(new HttpRequestException("502 Bad Gateway"))
            });
        }

        await Should.ThrowAsync<HttpRequestException>(() => _liveConnection.ConnectAsync());

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (_connectionStore.State.Status != ConnectionStatus.Connected && DateTime.UtcNow < deadline)
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }

        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        _factory.Created.Count.ShouldBe(7);
    }

    // A rebuild that ran out of attempts (a renewal while the hub was slow to let anybody in) left the page
    // Disconnected for the visibility and online triggers, which a visible page on a steady network never
    // fires: its composer stayed disabled until somebody reloaded. It keeps trying by itself, as a first
    // connect does.
    [Fact]
    public async Task ARenewalWhoseRebuildRunsOutOfAttempts_KeepsTryingByItselfUntilLive()
    {
        await _liveConnection.ConnectAsync();
        foreach (var _ in Enumerable.Range(0, 6))
        {
            _factory.Enqueue(new FakeHubConnection
            {
                StartBehavior = _ => Task.FromException(new HttpRequestException("502 Bad Gateway"))
            });
        }

        await AdvanceUntilCompleteAsync(_liveConnection.RenewAsync());
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Disconnected);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (_connectionStore.State.Status != ConnectionStatus.Connected && DateTime.UtcNow < deadline)
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }

        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        _factory.Created.Count.ShouldBe(8);
    }

    // A refusal is the session check's answer, which no retry gets past. An installed app opens on
    // its cached client whatever the proxy would now say, so the first connect is where a suspended
    // household's page learns it: refused there, it is announced too.
    [Fact]
    public async Task ConnectAsync_FirstConnectRefused_IsAnnouncedAndNotTriedAgain()
    {
        var refused = new List<HubSessionRefused>();
        using var registration = _dispatcher.RegisterHandler<HubSessionRefused>(refused.Add);
        _factory.Enqueue(new FakeHubConnection
        {
            StartBehavior = _ => Task.FromException(Refusal(HttpStatusCode.Forbidden))
        });

        await Should.ThrowAsync<HttpRequestException>(() => _liveConnection.ConnectAsync());
        refused.ShouldBe([new HubSessionRefused(SignedOut: false)]);
        foreach (var _ in Enumerable.Range(0, 120))
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1);
        }

        _factory.Created.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ReconnectIfNeededAsync_ConnectedAndPingSucceeds_KeepsConnection()
    {
        await _liveConnection.ConnectAsync();
        var live = _factory.Created.Single();

        await _liveConnection.ReconnectIfNeededAsync();

        live.Disposed.ShouldBeFalse();
        _factory.Created.Count.ShouldBe(1);
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
    }

    [Fact]
    public async Task ReconnectIfNeededAsync_ConnectedButPingFails_Rebuilds()
    {
        await _liveConnection.ConnectAsync();
        var zombie = _factory.Created.Single();
        zombie.PingBehavior = _ => Task.FromException<bool>(new IOException("transport dead"));

        await _liveConnection.ReconnectIfNeededAsync();

        zombie.Disposed.ShouldBeTrue();
        _factory.Created.Count.ShouldBe(2);
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
    }

    // A slow line answers late, and so does a hub still busy with what the page asked before: torn down for
    // it, a healthy connection was lost at every return to the app.
    [Fact]
    public async Task ReconnectIfNeededAsync_ConnectedAndPingIsSlow_KeepsTheConnection_AndLetsTheOneBegunBesideItGo()
    {
        await _liveConnection.ConnectAsync();
        var live = _factory.Created.Single();
        var answering = new TaskCompletionSource<bool>();
        live.PingBehavior = _ => answering.Task;
        var beside = Hung();
        _factory.Enqueue(beside);

        var reconnect = _liveConnection.ReconnectIfNeededAsync();
        await _timeProvider.AdvancePastAsync(_probeWait);
        await Tests.Eventually.Until(() => _factory.Created.Count == 2, "another connection to be begun beside it");
        live.Disposed.ShouldBeFalse();
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        answering.SetResult(true);
        await reconnect;

        live.Disposed.ShouldBeFalse();
        await Tests.Eventually.Until(() => beside.Disposed, "the connection no longer needed to be let go");
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        _connectionStore.State.Epoch.ShouldBe(1);
        live.Raise("OnTopicChanged", TopicCreated("topic-1"));
        _topicsStore.State.Topics.ShouldContain(topic => topic.TopicId == "topic-1");
    }

    // Dead over a socket no close was ever told of, it answers nothing at all: the one begun beside it takes
    // its place as soon as it is live.
    [Fact]
    public async Task ReconnectIfNeededAsync_ConnectedAndPingIsNeverAnswered_IsReplacedByTheOneBegunBesideIt()
    {
        await _liveConnection.ConnectAsync();
        var zombie = _factory.Created.Single();
        zombie.PingBehavior = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(_ => false, ct);
        var statuses = new List<ConnectionStatus>();
        using var subscription = _connectionStore.StateObservable.Subscribe(state => statuses.Add(state.Status));

        var reconnect = _liveConnection.ReconnectIfNeededAsync();
        await _timeProvider.AdvancePastAsync(_probeWait);
        await reconnect;
        zombie.Raise("OnTopicChanged", TopicCreated("topic-1"));

        zombie.Disposed.ShouldBeTrue();
        _factory.Created.Count.ShouldBe(2);
        _connectionStore.State.Status.ShouldBe(ConnectionStatus.Connected);
        _connectionStore.State.Epoch.ShouldBe(2);
        statuses.ShouldNotContain(ConnectionStatus.Disconnected);
        _topicsStore.State.Topics.ShouldBeEmpty();
    }

    // The hub's session check answering the connection — signed out (401), or let in no longer
    // (403: a suspended household) — is not a network to wait out. Retried, a signed-out page asked
    // the accounts service once a second for as long as it stayed open, and the person sat on
    // "Reconnecting" with no way to sign in again; the page is handed to the proxy instead, which
    // says what it is now.
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task TheConnectionClosesRefused_ItIsNotRebuilt_AndTheRefusalIsAnnounced(HttpStatusCode status)
    {
        var refused = new List<HubSessionRefused>();
        using var _ = _dispatcher.RegisterHandler<HubSessionRefused>(refused.Add);
        await _liveConnection.ConnectAsync();

        await AdvanceUntilCompleteAsync(_factory.Created.Single().RaiseClosedAsync(Refusal(status)));

        _factory.Created.Count.ShouldBe(1);
        refused.ShouldBe([new HubSessionRefused(SignedOut: status == HttpStatusCode.Unauthorized)]);
    }

    [Fact]
    public async Task ARebuildTheHubRefuses_StopsAtTheFirstAttempt_AndTheRefusalIsAnnounced()
    {
        var refused = new List<HubSessionRefused>();
        using var _ = _dispatcher.RegisterHandler<HubSessionRefused>(refused.Add);
        await _liveConnection.ConnectAsync();
        _factory.Created.Single().State = HubConnectionState.Reconnecting;
        _factory.CreateBehavior = () => new FakeHubConnection
        {
            StartBehavior = _ => Task.FromException(Refusal(HttpStatusCode.Unauthorized))
        };

        var reconnect = _liveConnection.ReconnectIfNeededAsync();
        await AdvanceUntilCompleteAsync(reconnect);

        _factory.Created.Count.ShouldBe(2);
        refused.ShouldBe([new HubSessionRefused(SignedOut: true)]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    public void TheAutomaticReconnect_GivesUpOnARefusal_AndKeepsTryingOtherwise(HttpStatusCode status, bool retries)
    {
        var delay = new AggressiveRetryPolicy().NextRetryDelay(new RetryContext
        {
            PreviousRetryCount = 3,
            RetryReason = Refusal(status)
        });

        (delay is not null).ShouldBe(retries);
    }

    // Before another attempt is made beside one that has not ended (each later wait is twice the last), and
    // before one is made beside a connection that has not answered.
    private static readonly TimeSpan _firstWait = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan _probeWait = TimeSpan.FromSeconds(1.5);

    private static FakeHubConnection Hung() =>
        new() { StartBehavior = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct) };

    private static HttpRequestException Refusal(HttpStatusCode status) =>
        new($"Response status code does not indicate success: {(int)status}.", null, status);

    private static TopicChangedNotification TopicCreated(string topicId) =>
        new(TopicChangeType.Created, topicId, TestChat.Topic(topicId));

    private async Task AdvanceUntilCompleteAsync(Task task)
    {
        foreach (var _ in Enumerable.Range(0, 20).TakeWhile(_ => !task.IsCompleted))
        {
            _timeProvider.Advance(TimeSpan.FromMilliseconds(500));
            await SettleAsync();
        }

        task.IsCompleted.ShouldBeTrue();
        await task;
    }

    // Real (not fake) delay so continuations queued on the thread pool by a time
    // advance get a chance to run before the next assertion or advance.
    private static Task SettleAsync() => Task.Delay(50);

    public void Dispose()
    {
        _connectionStore.Dispose();
        _topicsStore.Dispose();
    }
}