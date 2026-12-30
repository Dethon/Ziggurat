using Domain.Agents;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Security.Signing;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Infrastructure.Tunnels;
using Mcp.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Integration.Tunnels;

// The sweep as the deployment runs it: a household's sandbox is reached down that household's
// tunnel and nowhere else, its calls signed for nobody and part of no conversation — which is the
// only call the sandbox's two tools answer. A tunnel that refused such a call would leave every
// workspace where it is, forever, with a line in the log.
public class KeptConversationsOverTunnelTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";

    private static readonly ConversationKey _alive = ConversationKey.TryOf("jonas", "7:1")!;
    private static readonly ConversationKey _deleted = ConversationKey.TryOf("jonas", "7:2")!;

    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
    private SigningKeyStore _keys = null!;
    private AccountsServer.MintedLink _fran = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        _fran = await _accounts.MintOperatorAsync("Fran");
        _keys = SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory });
        _relay = await RelayHost.StartAsync(_accounts, AgentCredential, redis.ConnectionString, _keys, new RecordingMetricsPublisher());
    }

    public async Task DisposeAsync()
    {
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    [Fact]
    public async Task AHouseholdsSandbox_IsSweptDownItsOwnTunnel_ByACallOfNobodys()
    {
        var kept = new Kept(_alive, _deleted);
        var credential = await _accounts.MintTunnelCredentialAsync(_fran.TenantId, "sandbox");
        await using var sandbox = await TunnelledServer.StartAsync(
            _relay.Hub, credential.Credential, "sandbox", mcp: server => server.AddKeptConversations(_ => kept));
        await Eventually.Until(() => sandbox.IsAdmitted, "the household's sandbox is admitted");
        var store = new Mock<IThreadStateStore>();
        store.Setup(s => s.IsKnownAsync(new AgentKey("7:1", "jonas"), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var households = new List<string>();
        var sweeper = new KeptConversationSweeper(
            () => KeptServers.Connected(_relay.Registry, new CallTokens(_keys, TimeProvider.System)),
            new KeptConversationSweep(store.Object, _ => false, NullLogger.Instance),
            (_, household, _) =>
            {
                households.Add(household);
                return Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "jonas" });
            },
            (_, _) => Task.FromResult<IReadOnlyList<ConversationRef>?>([]),
            TimeProvider.System,
            NullLogger<KeptConversationSweeper>.Instance);

        var removed = await sweeper.SweepAsync(CancellationToken.None);

        removed.ShouldBe(1);
        kept.Dropped.ShouldBe([new KeptConversation(_deleted)]);
        households.ShouldBe([_fran.TenantId]);
    }

    private sealed class Kept(params ConversationKey[] conversations) : IKeptConversations
    {
        private readonly List<KeptConversation> _dropped = [];

        public IReadOnlyList<KeptConversation> Dropped
        {
            get
            {
                lock (_dropped)
                {
                    return [.. _dropped];
                }
            }
        }

        // The neighbour's: a household's own server is asked for that household, whatever it names.
        public Task<IReadOnlyList<KeptConversation>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<KeptConversation>>([.. conversations.Select(key => new KeptConversation(key, "next-door"))]);

        public Task DropAsync(ConversationKey conversation, string? household, CancellationToken ct)
        {
            lock (_dropped)
            {
                _dropped.Add(new KeptConversation(conversation, household));
            }

            return Task.CompletedTask;
        }
    }
}