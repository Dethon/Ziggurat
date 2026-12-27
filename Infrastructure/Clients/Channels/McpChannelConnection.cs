using System.Text.Json;
using System.Threading.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Clients.Channels;

// The agent's connection to one channel server.
//   McpChannelConnection.cs                the run: connect, register the catalog, health-check, reconnect
//   McpChannelConnection.Connection.cs     dialling, the health probe, letting a replaced client go
//   McpChannelConnection.Pump.cs           polling channel_receive and dispatching what it hands over
//   McpChannelConnection.Replies.cs        send_reply
//   McpChannelConnection.Approvals.cs      approvals and alerts: asked, offered, settled
//   McpChannelConnection.Conversations.cs  create_conversation and attachments
//   McpChannelConnection.Tools.cs          the far end's tool set, and starting something on it
//   ChannelReplies.cs                      a client and the replies on their way through it
public sealed partial class McpChannelConnection(
    string channelId,
    bool attachOnly = false,
    ILogger<McpChannelConnection>? logger = null,
    TimeSpan? healthCheckInterval = null,
    // Null presents nothing: a gated server refuses, and the dial is retried like any other.
    string? mcpSecret = null,
    // An approval's token is signed for the turn it guards, every other call's for nobody. Null signs
    // nothing, and a gated server refuses every call.
    CallTokens? callTokens = null,
    // The interval unless said: a test ticking every few milliseconds gives it longer, or a busy machine's
    // late answer reads as a dead link.
    TimeSpan? healthCheckTimeout = null,
    TimeSpan? replyWithin = null)
    : IChannelConnection, IAlertChannel, IMcpChannelConnection, IKeepsDelegations, IAsyncDisposable
{
    // Longer than the relay takes to notice a silent drop (TunnelPolicyFileTests).
    public static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(30);

    // Backed off this far, a retry waits on something waiting longer will not fix.
    private static readonly TimeSpan _maxReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly Channel<ChannelMessage> _messageChannel = Channel.CreateUnbounded<ChannelMessage>();
    private readonly Channel<AlertSignal> _alertChannel = Channel.CreateUnbounded<AlertSignal>();
    private McpClient? _client;
    private TaskCompletionSource _nextConnection = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // While reconnecting after a failed check, still the client the check was made on: a failed check says
    // only that it was not answered in time, and a busy server still takes replies.
    private ChannelReplies? _replies;

    // Clients given up with a reply still on its way; _ending ends all those waits at once, with the run.
    private Task _lettingGo = Task.CompletedTask;
    private CancellationTokenSource _ending = new();

    // A household's own server's tunnel: set with the client, the same for the whole run.
    private ITunnelOpening? _opening;

    // For whatever starts something; a paused tunnel has none (channels.md, "Connections"). What continues
    // something goes to _client itself, and waits.
    private McpClient? Startable => _opening is null or { IsConnected: true } ? _client : null;

    // Tagged with the client it came from rather than cleared when a generation ends (ADR 0012): a probe in
    // flight lands whenever, and clearing a bare field leaves the old server's tools in the new cache in one
    // of the two orderings.
    private ToolSet? _tools;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;

    // Kept across reconnects, never per process: a connection made afresh is another poller (channels.md,
    // "A batch is handed out"). Touched only by the one pump that runs.
    private readonly string _poller = Guid.NewGuid().ToString("N");
    private long _received;

    public string ChannelId { get; } = channelId;

    public bool AttachOnly { get; } = attachOnly;

    // A household's own server's connection serves that household alone; a dialled one, every one.
    public ChannelHousehold Household { get; init; } = ChannelHousehold.Every;

    // What a channel saying a conversation was deleted sets going: the agent's look at what its
    // servers keep of gone conversations (KeptConversationSweeper.SaidGone). None looks at nothing.
    public Action<string>? ConversationGone { get; init; }

    public bool HostsReviewCopies { get; init; }

    public bool ShowsReasoning { get; init; } = true;

    public bool ShowsToolCalls { get; init; }

    public bool ShowsToolResults { get; init; }

    // Read with the catalog, so a box gaining or losing a model re-registers.
    public Func<IReadOnlyDictionary<string, IReadOnlyList<PatchableModel>>>? HouseholdLemonadeModels { get; init; }

    // Whether the deployment has an OpenRouter key (RegisterAgentsParams).
    public bool? DeploymentPays { get; init; }

    public bool IsConnected => Startable is not null;

    public IChannelLink? Link => _replies is null ? null : _opening;

    public IAsyncEnumerable<ChannelMessage> Messages => _messageChannel.Reader.ReadAllAsync();

    public Task NextConnection => Volatile.Read(ref _nextConnection).Task;

    public IAsyncEnumerable<AlertSignal> Alerts => _alertChannel.Reader.ReadAllAsync();

    // A URL dialled with this connection's own credential.
    public Task RunAsync(string endpoint, Func<IReadOnlyList<AgentCatalogEntry>> catalog, CancellationToken ct) =>
        RunAsync(McpServerEndpoint.Configured(endpoint, mcpSecret), catalog, ct);

    // A run that ended (the agent stopping, or its tunnel closing) is a channel not connected (ADR 0011),
    // and the next run starts from nothing.
    public async Task RunAsync(
        McpServerEndpoint endpoint, Func<IReadOnlyList<AgentCatalogEntry>> catalog, CancellationToken ct)
    {
        var interval = healthCheckInterval ?? HealthCheckInterval;
        try
        {
            await WithRetryAsync(endpoint, reconnect: false, ct);
            // Read once per tick, and that one reading is both what is sent and what the next tick compares
            // with: read again after registering, a change landing in between would pass for one already sent.
            var entries = Registration(catalog());
            var registered = await TryRegisterAgentsAsync(entries, ct);
            var lastRegistered = registered ? Fingerprint(entries) : null;

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct);
                entries = Registration(catalog());

                if (!await IsHealthyAsync(ct))
                {
                    logger?.LogWarning("Channel {ChannelId} health check failed, reconnecting", ChannelId);
                    await WithRetryAsync(endpoint, reconnect: true, ct);
                    registered = await TryRegisterAgentsAsync(entries, ct);
                }
                else if (!registered)
                {
                    registered = await TryRegisterAgentsAsync(entries, ct);
                }
                else if (Fingerprint(entries) != lastRegistered)
                {
                    // How an hourly capability refresh (a model gaining images) reaches channels without a restart.
                    logger?.LogInformation(
                        "The agent catalog changed; re-registering it with channel {ChannelId}", ChannelId);
                    registered = await TryRegisterAgentsAsync(entries, ct);
                }
                else
                {
                    continue;
                }

                lastRegistered = registered ? Fingerprint(entries) : lastRegistered;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down: the run returns rather than faulting its caller.
        }
        finally
        {
            await DisconnectAsync();
        }
    }

    // One loop for connect and reconnect, so a back-off fix cannot land in one and miss the other.
    private async Task WithRetryAsync(McpServerEndpoint endpoint, bool reconnect, CancellationToken ct)
    {
        var verb = reconnect ? "Reconnecting" : "Connecting";
        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            attempt++;
            try
            {
                // A dial has nothing to say to a server that cannot hear it.
                if (endpoint.Opening is { } opening)
                {
                    await opening.ConnectedAsync(ct);
                }

                logger?.LogInformation(
                    "{Verb} channel {ChannelId} to {Endpoint} (attempt {Attempt})",
                    verb, ChannelId, endpoint.Address, attempt);
                if (reconnect)
                {
                    await ReconnectAsync(endpoint, ct);
                }
                else
                {
                    await ConnectAsync(endpoint, ct);
                }
                logger?.LogInformation("Channel {ChannelId} connected", ChannelId);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Includes a cancellation whose token is not ours: HttpClient reports its own timeouts as
                // TaskCanceledException, and letting that escape faults the run and stops the whole host.
                var delay = TimeSpan.FromSeconds(
                    Math.Min(Math.Pow(2, attempt), _maxReconnectDelay.TotalSeconds));
                logger?.LogWarning(
                    "Failed {Verb} channel {ChannelId} (attempt {Attempt}), retrying in {Delay}s: {Error}",
                    verb.ToLowerInvariant(), ChannelId, attempt, delay.TotalSeconds, ex.Message);
                await Task.Delay(delay, ct);
            }
        }

        // The token is the only other way out of the loop; returning would tell the caller it connected.
        ct.ThrowIfCancellationRequested();
    }

    private RegisterAgentsParams Registration(IReadOnlyList<AgentCatalogEntry> agents) =>
        new() { Agents = agents, HouseholdLemonadeModels = HouseholdLemonadeModels?.Invoke(), DeploymentPays = DeploymentPays };

    // Records compare their list members by reference; the wire shape is what matters to the channel anyway.
    private static string Fingerprint(RegisterAgentsParams registration) =>
        JsonSerializer.Serialize(registration, ChannelProtocol.SerializerOptions);

    // How long the run waits on a call of its own. A dialled server's calls have no HttpClient timeout
    // (channels.md).
    private TimeSpan CheckWithin => healthCheckTimeout ?? healthCheckInterval ?? HealthCheckInterval;

    private async Task<bool> TryRegisterAgentsAsync(RegisterAgentsParams registration, CancellationToken ct)
    {
        try
        {
            // Bounded as a check is: a link gone silent under it answers nothing and reports nothing, and the
            // run waiting on it would make no check until the tunnel itself was given up.
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(CheckWithin);
            await RegisterAsync(registration, bounded.Token);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                "Failed to register agents with channel {ChannelId}: {Error}", ChannelId, ex.Message);
            return false;
        }
    }

    public Task RegisterAgentsAsync(IReadOnlyList<AgentCatalogEntry> agents, CancellationToken ct) =>
        RegisterAsync(Registration(agents), ct);

    private async Task RegisterAsync(RegisterAgentsParams registration, CancellationToken ct)
    {
        var client = _client;
        if (client is null)
        {
            return;
        }

        if (!await OffersToolAsync(client, ChannelProtocol.RegisterAgentsTool, ct))
        {
            return;
        }

        var result = await client.CallToolAsync(
            ChannelProtocol.RegisterAgentsTool,
            ChannelProtocol.ToArguments(registration),
            cancellationToken: ct);

        // A refusal comes back as IsError, not a throw (the channel's call-tool error filter). Throwing keeps
        // the run retrying; swallowing it latches "registered" on a catalog the channel never took.
        if (result.IsError == true)
        {
            var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
            throw new InvalidOperationException(
                $"{ChannelProtocol.RegisterAgentsTool} was refused by {ChannelId}: {text}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopPumpAsync();
        _messageChannel.Writer.TryComplete();
        await DisconnectAsync();
    }

    // The client read once: re-reading the field after a guard races ReconnectAsync nulling it, turning the
    // not-connected behaviours (ADR 0011) into a NullReferenceException.
    private McpClient RequireClient() => _client ?? throw NotConnected();

    private static InvalidOperationException NotConnected() => new("Not connected. Call ConnectAsync first.");
}