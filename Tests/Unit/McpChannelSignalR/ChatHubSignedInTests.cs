using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Security;
using Mcp.Hosting;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Modules;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;

using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// The hub knows its person from the proxy: the assertion the session check signs, copied onto every
// request it lets through and verified against the accounts service's keys — never the three plain
// headers beside it. A connection that arrives without a believable one did not come through the
// check and is refused before it can read a transcript, change a topic or answer an approval; one
// that arrives with one is that person, with nothing to say about who it is. Asked over a real
// connection to a hub registered the way the server registers it, because both the registration
// and the refusal are the hub pipeline's and a call on a hub instance skips them.
public sealed class ChatHubSignedInTests : IAsyncLifetime
{
    private const string Fran = "0123456789abcdef0123456789abcdef";
    private const string Home = "fedcba9876543210fedcba9876543210";

    private readonly SessionService _sessionService = new();
    private readonly StreamService _streamService;
    private readonly Mock<IThreadStateStore> _store = new();
    private readonly Mock<IPushSubscriptionStore> _pushStore = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"attachments-{Guid.NewGuid():N}");
    private readonly List<HubConnection> _connections = [];
    private readonly ChannelInbox _inbox = new(new FakeTimeProvider());
    private readonly FakeSessionAccounts _accounts = new();
    private WebApplication _app = null!;

    public ChatHubSignedInTests()
    {
        _streamService = new StreamService(
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);
    }

    public async Task InitializeAsync()
    {
        var attachmentSettings = new AttachmentSettings { StoragePath = _root };
        var time = new FakeTimeProvider();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddChatSignalR()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(_sessionService)
            .AddSingleton(_streamService)
            .AddSingleton(new ApprovalService(
            _streamService,
            _sessionService,
            new Mock<IThreadStateStore>().Object,
                new Mock<IHubNotificationSender>().Object,
                new Mock<IPushNotificationService>().Object,
                new AccountConnections(),
                NullLogger<ApprovalService>.Instance))
            .AddSingleton(new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast))
            .AddSingleton<ISessionAccounts>(_accounts)
            .AddSingleton<IHouseholdConfiguration>(new HouseholdSpacesAccounts())
            .AddSingleton(new Mock<IAgentCatalog>().Object)
            .AddSingleton(_store.Object)
            .AddSingleton(_pushStore.Object)
            .AddSingleton(new AttachmentService(
                attachmentSettings,
                new AttachmentTickets(attachmentSettings, time),
                new AttachmentStore(attachmentSettings, new RetentionSettings(), new FakeConversationLiveness(), time, NullLogger<AttachmentStore>.Instance),
                NullLogger<AttachmentService>.Instance))
            .AddSingleton(new Mock<IHubNotificationSender>().Object)
            .AddSingleton(new RetentionSettings())
            .AddSingleton(new DictationSettings()).AddSingleton(new VoiceModeSettings()).AddSingleton(HubParts.Speech())
            .AddSingleton(TestAssertions.Verifier())
            .AddHostedService<QueueDispatcher>();

        _app = builder.Build();
        _app.MapHub<ChatHub>("/hubs/chat");
        await _app.StartAsync();
    }

    private const string Somebody = "91eb477ecd34251c52fd4493523a0334";
    private const string Phone = "5e55105e55105e55105e55105e55105e";
    private const string Laptop = "1a9701a9701a9701a9701a9701a9701a";

    private static Dictionary<string, string> SignedInOn(string sessionId) =>
        Forwarded(Fran, TestAssertions.Of(new Account(Home, Fran), ChannelIds.SignalR, ["owner"], sessionId: sessionId));

    // The session check's four headers as the proxy copies them: the plain three naming whoever a
    // test likes, and the assertion, signed with the accounts service's test key, naming the person
    // and the session it checked.
    private static Dictionary<string, string> SignedIn(string userId = Fran, string? plainUserId = null) =>
        Forwarded(plainUserId ?? userId,
            TestAssertions.Of(new Account(Home, userId), ChannelIds.SignalR, ["owner", "operator"], sessionId: Phone));

    private static Dictionary<string, string> Forwarded(string plainUserId, string? assertion)
    {
        var headers = new Dictionary<string, string>
        {
            [ForwardedAccount.UserHeader] = plainUserId,
            [ForwardedAccount.TenantHeader] = Home,
            [ForwardedAccount.RolesHeader] = "owner,operator"
        };
        if (assertion is not null)
        {
            headers[ForwardedAccount.AssertionHeader] = assertion;
        }

        return headers;
    }

    // No assertion beside the plain headers, which anything on the compose network could write; one
    // signed by a key the accounts service does not publish; one signed for another app's route; and
    // the household's guest, who is nobody to the chat client.
    public static TheoryData<string, string?> Unbelieved => new()
    {
        { "none", null },
        { "forged", TestAssertions.Forged(new Account(Home, Fran), ChannelIds.SignalR) },
        { "for sugary", TestAssertions.Of(new Account(Home, Fran), "sugary") },
        { "the guest", TestAssertions.OfGuest(Home, ChannelIds.SignalR) }
    };

    // The handshake is answered before the hub has looked at the request, so the refusal is the
    // connection being closed under the caller, with the reason in the close.
    [Theory]
    [MemberData(nameof(Unbelieved))]
    public async Task AConnectionWithoutABelievableAssertion_IsClosed(string _, string? assertion)
    {
        var connection = await ConnectAsync(Forwarded(Fran, assertion), out var closed);

        var reason = await closed.WaitAsync(TimeSpan.FromSeconds(10));

        reason.ShouldNotBeNull().Message.ShouldContain("not signed in");
        await Should.ThrowAsync<Exception>(
            () => connection.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", "jack", 7L, 42L));
        _store.VerifyNoOtherCalls();
        _pushStore.VerifyNoOtherCalls();
    }

    // Who the connection is was settled when it arrived, so there is nothing left for the browser
    // to say about it: the call that used to take a name is gone.
    [Fact]
    public async Task NamingYourself_IsNotAHubCall()
    {
        var connection = await ConnectAsync(SignedIn(), out _);

        await Should.ThrowAsync<HubException>(() => connection.InvokeAsync("RegisterUser", "someone-else"));
    }

    // The turn is the person's account, named by the proxy's session check: the principal carries
    // the household and the user it vouched for, and the sender is the name the account goes by.
    [Fact]
    public async Task AMessagesTurn_ActsForTheSignedInAccountUnderItsName()
    {
        _accounts.Names[Fran] = "Fran";
        _sessionService.StartSession("topic-1", "jack", 7, 42, null);
        var connection = await ConnectAsync(SignedIn(), out _);
        await ReceiveAsync();

        Send(connection, "hello");

        var turn = await SingleTurnAsync();
        turn.Principal.ShouldBe(new Principal("signalr", Fran, new Account(Home, Fran)));
        turn.Sender.ShouldBe("Fran");
    }

    // Who the connection is was signed; plain headers naming somebody else change nothing.
    [Fact]
    public async Task AnAssertionNamingFran_UnderHeadersNamingSomebodyElse_ActsForFran()
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, null);
        var connection = await ConnectAsync(SignedIn(Fran, plainUserId: Somebody), out _);
        await ReceiveAsync();

        Send(connection, "hello");

        (await SingleTurnAsync()).Principal.ShouldBe(new Principal("signalr", Fran, new Account(Home, Fran)));
    }

    // The connection's own assertion was checked as it arrived and lives ten minutes, while a chat
    // client stays connected for hours: every turn carries one the accounts service signed for it,
    // naming the connection's person on the chat hub's channel, which is what the agent believes.
    [Fact]
    public async Task EveryTurn_CarriesAFreshAssertionOfTheConnectionsPerson()
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, null);
        var connection = await ConnectAsync(SignedIn(), out _);
        await ReceiveAsync();

        Send(connection, "one");
        var first = await SingleTurnAsync();
        (await connection.InvokeAsync<bool>("EnqueueMessage", "topic-1", "two", null, null, null)).ShouldBeTrue();
        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "7:42", Content = "one answered", ContentType = ReplyContentType.Text, IsComplete = true
        });
        var second = await SingleTurnAsync();

        _accounts.Asked.Distinct().ShouldBe([(Fran, Phone)]);
        // Asked as it was queued, then again as it left.
        first.Assertion.ShouldBe(_accounts.Issued[^3]);
        second.Assertion.ShouldBe(_accounts.Issued[^1]);
        second.Assertion.ShouldNotBe(first.Assertion);
        var verified = await TestAssertions.Verifier().VerifyTurnAsync(second.Assertion, "signalr", CancellationToken.None);
        verified.ShouldBeOfType<TurnAdmission.Admitted>().Identity.Account.ShouldBe(new Account(Home, Fran));
    }

    // A session revoked on the account page while its chat client stays connected: the connection
    // was settled as it arrived, but every turn asks for the session again, so the next one is
    // answered as signed out and the agent is sent nothing.
    [Fact]
    public async Task ATurnAfterTheConnectionsSessionWasRevoked_IsAnsweredSignedOut_AndNotSent()
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, null);
        var connection = await ConnectAsync(SignedIn(), out _);
        await ReceiveAsync();
        _accounts.Revoked.Add(Phone);

        var chunks = await ReadAllAsync(connection.StreamAsync<ChatStreamMessage>(
            "SendMessage", "topic-1", "hello", null, null, null));

        chunks.ShouldContain(c => c.Error != null && c.Error.Contains("signed out") && c.IsComplete);
        await Eventually.Settle();
        (await ReceiveAsync()).ShouldBeEmpty();
    }

    // A device signed out from another one — its session revoked on the account page, or every
    // session of a passkey revoked there — must stop hearing the person at once: until it tried to
    // send it stayed in the person's groups, was pushed their new private conversations and read
    // them. Told the person's sessions ended, the hub closes each connection whose session the
    // accounts service no longer vouches for, and leaves their other devices connected.
    [Fact]
    public async Task WhenAPersonsSessionsEnded_TheConnectionsOfEndedSessionsAreClosed_AndTheRestKept()
    {
        _store.Setup(s => s.GetHistoryAsync("jack", 7, 42)).ReturnsAsync([]);
        var phone = await ConnectAsync(SignedInOn(Phone), out var phoneClosed);
        var laptop = await ConnectAsync(SignedInOn(Laptop), out var laptopClosed);
        // A client's start returns at the handshake, while the hub may still be settling who the
        // connection is — which is where it is held by its session. A call is answered only after
        // that, so one on each says both are held before their sessions are ended.
        await phone.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", "jack", 7L, 42L);
        await laptop.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", "jack", 7L, 42L);
        _accounts.Revoked.Add(Phone);

        await _app.Services.GetRequiredService<SessionConnections>()
            .CloseEndedAsync(new SessionsEnded(Home, Fran), CancellationToken.None);

        (await phoneClosed.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeNull();
        await Should.ThrowAsync<Exception>(
            () => phone.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", "jack", 7L, 42L));
        (await laptop.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", "jack", 7L, 42L)).ShouldBeEmpty();
        laptopClosed.IsCompleted.ShouldBeFalse();
    }

    // An accounts service that cannot be asked just now closes nothing: an outage is not a revocation.
    [Fact]
    public async Task WhenEndedSessionsCannotBeChecked_NoConnectionIsClosed()
    {
        _store.Setup(s => s.GetHistoryAsync("jack", 7, 42)).ReturnsAsync([]);
        var phone = await ConnectAsync(SignedInOn(Phone), out var phoneClosed);
        // Held by its session first (see above), or nothing is there to leave open.
        await phone.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", "jack", 7L, 42L);
        _accounts.Fails = true;

        await _app.Services.GetRequiredService<SessionConnections>()
            .CloseEndedAsync(new SessionsEnded(Home, Fran), CancellationToken.None);

        _accounts.Fails = false;
        (await phone.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", "jack", 7L, 42L)).ShouldBeEmpty();
        phoneClosed.IsCompleted.ShouldBeFalse();
    }

    // A conversation is kept for what was said in it. One whose first message was refused because its
    // person was signed out or disabled since never held a message, and nobody can carry on in it as
    // them: it is forgotten rather than left in the list empty. One that has held messages is kept.
    [Theory]
    [InlineData(0, true)]
    [InlineData(4, false)]
    public async Task ATurnRefusedAsSignedOut_ForgetsItsConversationOnlyIfItNeverHeldAMessage(long held, bool forgotten)
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, null);
        _store.Setup(s => s.GetTopicAsync(Home, "jack", 7, "topic-1"))
            .ReturnsAsync(new TopicMetadata("topic-1", 7, 42, "jack", "hello", DateTimeOffset.UnixEpoch, null)
            {
                MessageCount = held, OwnerId = Fran, TenantId = Home
            });
        var connection = await ConnectAsync(SignedIn(), out _);
        await ReceiveAsync();
        _accounts.Revoked.Add(Phone);

        await ReadAllAsync(connection.StreamAsync<ChatStreamMessage>("SendMessage", "topic-1", "hello", null, null, null));

        _store.Verify(s => s.DeleteTopicAsync(Home, "jack", 7, "topic-1"), forgotten ? Times.Once() : Times.Never());
    }

    // Refused for a reason that passes, its words go back to a person who sends them again there: forgotten, the
    // conversation they go on in would be in nobody's list.
    [Fact]
    public async Task ATurnRefusedForNow_KeepsItsConversation()
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, null);
        GivenFransTopic();
        var connection = await ConnectAsync(SignedIn(), out _);
        await ReceiveAsync();
        _accounts.Fails = true;

        var receipt = await connection.StreamAsync<SendReceipt>("SendTurn", new TurnRequest("topic-1", "c-1", "hello")).SingleAsync();

        receipt.ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.Unvouched));
        _store.Verify(s => s.DeleteTopicAsync(Home, "jack", 7, "topic-1"), Times.Never());
    }

    // The hub takes one ordinary call of a connection at a time, and a send waits on the accounts service: a stop
    // held up behind it would come once the turn is the agent's.
    [Fact]
    public async Task AStop_ReachesTheHub_WhileTheSameConnectionsSendIsStillBeingChecked()
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, null);
        GivenFransTopic();
        var connection = await ConnectAsync(SignedIn(), out _);
        await ReceiveAsync();
        // A start returns at the handshake: a call answered says the connection's own person was asked about already.
        await connection.InvokeAsync<bool>("Ping");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _accounts.Meanwhile = () =>
        {
            asked.TrySetResult();
            return answer.Task;
        };
        var sending = connection.StreamAsync<SendReceipt>("SendTurn", new TurnRequest("topic-1", "c-1", "hello")).SingleAsync().AsTask();
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await connection.InvokeAsync("CancelTopic", "topic-1").WaitAsync(TimeSpan.FromSeconds(10));

        answer.SetResult();
        (await sending).Outcome.ShouldBe(SendOutcome.Queued);
        (await connection.InvokeAsync<IReadOnlyList<ReturnedMessage>>("TakeReturned", "topic-1"))
            .Select(m => m.Content).ShouldBe(["hello"]);
    }

    // An assertion that names no session is nobody's session to refresh: an assertion the session
    // check signed names its session, so one naming none did not come from a sign-in this connection
    // can keep being vouched for.
    [Fact]
    public async Task AConnectionWhoseAssertionNamesNoSession_StartsNoTurn()
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, null);
        var connection = await ConnectAsync(
            Forwarded(Fran, TestAssertions.Of(new Account(Home, Fran), ChannelIds.SignalR, ["owner"])), out _);
        await ReceiveAsync();

        var chunks = await ReadAllAsync(connection.StreamAsync<ChatStreamMessage>(
            "SendMessage", "topic-1", "hello", null, null, null));

        chunks.ShouldContain(c => c.Error != null && c.Error.Contains("signed out") && c.IsComplete);
        _accounts.Asked.ShouldBeEmpty();
        await Eventually.Settle();
        (await ReceiveAsync()).ShouldBeEmpty();
    }

    // A connection whose person the accounts service cannot vouch for right now still opens — a name
    // it could not give turns nobody away — but no turn leaves without the service's word: the
    // stream ends in an error, and the agent is sent nothing it would have to refuse.
    [Fact]
    public async Task WhenThePersonCannotBeVouchedFor_TheTurnIsAnsweredWithAnErrorAndNotSent()
    {
        _accounts.Fails = true;
        _sessionService.StartSession("topic-1", "jack", 7, 42, null);
        var connection = await ConnectAsync(SignedIn(), out _);
        await ReceiveAsync();

        var chunks = await ReadAllAsync(connection.StreamAsync<ChatStreamMessage>(
            "SendMessage", "topic-1", "hello", null, null, null));

        chunks.ShouldContain(c => !string.IsNullOrEmpty(c.Error) && c.IsComplete);
        await Eventually.Settle();
        (await ReceiveAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task APushSubscription_IsKeptUnderTheSignedInPersonAndTheirSession()
    {
        var connection = await ConnectAsync(SignedIn(), out _);
        // What the browser says of its session is not believed: the connection's own is kept.
        var subscription = new PushSubscriptionDto("https://push.example/1", "key", "auth") { SessionId = "forged" };

        await connection.InvokeAsync("SubscribePush", subscription);
        await connection.InvokeAsync("UnsubscribePush", "https://push.example/1");

        var kept = subscription with { SessionId = Phone };
        _pushStore.Verify(s => s.SaveAsync(new Account(Home, Fran), kept, It.IsAny<string>(), null, It.IsAny<CancellationToken>()));
        _pushStore.Verify(s => s.RemoveAsync(Fran, "https://push.example/1", It.IsAny<CancellationToken>()));
    }

    // Broadcast discards an item with no subscriber registered, so the agent's pump polls once
    // before anything is emitted for the turn to be there to read.
    // What a connection may see is read off the assertion it arrived with, and a page hears that the
    // household's people changed only on a connection already in the household's group. One that was
    // opening as the change was announced heard nothing and kept what its assertion said for as long as it
    // lived: a member whose WebChat an owner had just turned off stayed in the chat (once in twenty runs of
    // the E2E tests that change one household's people side by side). So the group is joined before the
    // accounts service is asked anything, and a change announced while it is asked reaches the connection.
    [Fact]
    public async Task AnAccessChangeAnnouncedWhileAConnectionOpens_ReachesIt()
    {
        var household = _app.Services.GetRequiredService<IHubContext<ChatHub>>().Clients.Group(TopicAudience.Household(Home));
        _accounts.Meanwhile = () =>
        {
            _accounts.Meanwhile = () => Task.CompletedTask;
            return household.SendAsync("OnAccessChanged", new AccessChangedNotification());
        };

        var told = await ConnectCountingAccessChangesAsync(SignedIn());

        await Eventually.Until(() => told() == 1, "the opening connection to hear the access change");
    }

    // And a change made after the session check signed the assertion but announced before the group was
    // joined is in neither: the person's session is read once the connection is in the group, and one that
    // no longer says what the assertion did is told to open a fresh connection, as the announcement would
    // have told it.
    [Theory]
    [InlineData("a role taken away")]
    [InlineData("the session gone, or WebChat turned off")]
    public async Task AConnectionWhoseAssertionIsAlreadyOutOfDateAsItOpens_IsToldToOpenAFreshOne(string change)
    {
        if (change == "a role taken away")
        {
            _accounts.Roles = ["member"];
        }
        else
        {
            _accounts.Revoked.Add(Phone);
        }

        var told = await ConnectCountingAccessChangesAsync(SignedIn());

        await Eventually.Until(() => told() == 1, "the connection to be told its access changed");
    }

    // Nothing is said to a connection whose assertion still holds, or it would renew for ever; nor to one
    // the accounts service could not answer about, since an outage is not a change.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConnectionWhoseAssertionStillHolds_OrCannotBeCheckedJustNow_IsToldNothing(bool unreachable)
    {
        _accounts.Fails = unreachable;

        var told = await ConnectCountingAccessChangesAsync(SignedIn());

        await Eventually.Settle();
        told().ShouldBe(0);
        _accounts.Asked.ShouldHaveSingleItem();
    }

    private void GivenFransTopic()
    {
        var topic = new TopicMetadata("topic-1", 7, 42, "jack", "hello", DateTimeOffset.UnixEpoch, null)
        {
            MessageCount = 0, OwnerId = Fran, TenantId = Home
        };
        _store.Setup(s => s.GetTopicAsync(Home, "jack", 7, "topic-1")).ReturnsAsync(topic);
        _store.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("jack", 7, 42)).ReturnsAsync(topic);
    }

    private Task<IReadOnlyList<ChannelInboxItem>> ReceiveAsync() =>
        _inbox.ReceiveAsync("channel-signalr", TimeSpan.Zero, CancellationToken.None);

    // The reply stream stays open while the agent is listening, and nothing answers here, so the
    // send is started and left running for the connection's disposal to end.
    private static void Send(HubConnection connection, string message) =>
        _ = connection.StreamAsync<ChatStreamMessage>("SendMessage", "topic-1", message, null, null, null)
            .GetAsyncEnumerator().MoveNextAsync().AsTask();

    private async Task<ChannelMessageNotification> SingleTurnAsync()
    {
        List<ChannelMessageNotification> turns = [];
        await Eventually.Until(async () =>
        {
            turns.AddRange((await ReceiveAsync()).Select(i => i.Message).OfType<ChannelMessageNotification>());
            return turns.Count > 0;
        }, "the turn to reach the agent");
        return turns.ShouldHaveSingleItem();
    }

    // The accounts service as the hub asks it: every session it is asked about is its person's, under
    // the name a test gave them or their id, answered with a fresh assertion of them on the chat hub's
    // channel — each one kept, so a test can tell which answer a turn carried — until a test revokes it.
    private sealed class FakeSessionAccounts : ISessionAccounts
    {
        private readonly Lock _lock = new();
        private readonly List<(string UserId, string SessionId)> _asked = [];
        private readonly List<string> _issued = [];

        public Dictionary<string, string> Names { get; } = [];
        public HashSet<string> Revoked { get; } = [];
        public bool Fails { get; set; }

        // What the person's roles are by now, which the session check may have signed otherwise a moment ago.
        public IReadOnlyList<string> Roles { get; set; } = ["owner", "operator"];

        // Run as the service is asked, before it answers: what happened in the household meanwhile.
        public Func<Task> Meanwhile { get; set; } = () => Task.CompletedTask;

        public IReadOnlyList<(string UserId, string SessionId)> Asked
        {
            get
            {
                lock (_lock)
                {
                    return [.. _asked];
                }
            }
        }

        public IReadOnlyList<string> Issued
        {
            get
            {
                lock (_lock)
                {
                    return [.. _issued];
                }
            }
        }

        public async Task<SessionStanding> SessionAsync(string userId, string sessionId, CancellationToken ct)
        {
            await Meanwhile();
            return await AnswerAsync(userId, sessionId);
        }

        private Task<SessionStanding> AnswerAsync(string userId, string sessionId)
        {
            lock (_lock)
            {
                _asked.Add((userId, sessionId));
                if (Fails)
                {
                    return Task.FromException<SessionStanding>(AccountsAway.Failure());
                }

                if (Revoked.Contains(sessionId))
                {
                    return Task.FromResult<SessionStanding>(new SessionStanding.Ended());
                }

                var account = new Account(Home, userId);
                var assertion = TestAssertions.Of(account, ChannelIds.SignalR, [.. Roles], sessionId: sessionId);
                _issued.Add(assertion);
                return Task.FromResult<SessionStanding>(
                    new SessionStanding.Live(new ResolvedAccount(account, Names.GetValueOrDefault(userId, userId), assertion)));
            }
        }
    }

    // Told of an access change or not, counted from before the connection starts: the hub may say so as
    // it opens.
    private async Task<Func<int>> ConnectCountingAccessChangesAsync(IReadOnlyDictionary<string, string> headers)
    {
        var told = 0;
        await ConnectAsync(headers, out _, connection =>
            connection.On<AccessChangedNotification>("OnAccessChanged", _ => Interlocked.Increment(ref told)));
        return () => Volatile.Read(ref told);
    }

    private Task<HubConnection> ConnectAsync(
        IReadOnlyDictionary<string, string> headers, out Task<Exception?> closed, Action<HubConnection>? listening = null)
    {
        var server = _app.GetTestServer();
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "hubs/chat"), options =>
            {
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                headers.ToList().ForEach(h => options.Headers[h.Key] = h.Value);
            })
            .Build();
        var closing = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += ex =>
        {
            closing.TrySetResult(ex);
            return Task.CompletedTask;
        };
        closed = closing.Task;
        _connections.Add(connection);
        listening?.Invoke(connection);
        return StartAsync(connection);
    }

    private static async Task<HubConnection> StartAsync(HubConnection connection)
    {
        await connection.StartAsync();
        return connection;
    }

    // Bounded, so a stream that never ends fails here instead of waiting for a reply.
    private static async Task<List<ChatStreamMessage>> ReadAllAsync(IAsyncEnumerable<ChatStreamMessage> stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await stream.ToListAsync(timeout.Token);
    }

    public async Task DisposeAsync()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }

        // Stopped first: it ends its side of every connection while there are still services to do it with.
        await _app.StopAsync();
        await _app.DisposeAsync();
        _streamService.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}