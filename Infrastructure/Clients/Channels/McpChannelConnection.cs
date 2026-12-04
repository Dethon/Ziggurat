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

// The agent's connection to one channel server. Not connected is five behaviours (ADR 0011).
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
    // The channel server's own credential, presented on every dial. Null presents nothing, which a gated
    // server refuses; the dial is then retried like any other.
    string? mcpSecret = null,
    // Every call is a tool call the server's gate asks a token for: an approval signed for the turn it
    // guards, the rest (the poll, a reply, the catalog) for nobody. Null signs nothing, and a gated server
    // refuses every call.
    CallTokens? callTokens = null,
    // How long one probe may take before the link counts as down; the interval unless said otherwise. A test
    // ticking every few milliseconds gives it longer, or a busy machine's late answer reads as a dead link.
    TimeSpan? healthCheckTimeout = null,
    // How long a reply still on its way has once a check has failed; HealthCheckInterval unless a test says.
    TimeSpan? replyWithin = null)
    : IChannelConnection, IAlertChannel, IMcpChannelConnection, IAsyncDisposable
{
    // Longer than the relay takes to notice a silent drop, so a check that the drop failed is known to
    // have been failed by it (TunnelPolicyFileTests).
    public static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(30);

    // Backed off this far, a retry waits on something waiting longer will not fix.
    private static readonly TimeSpan _maxReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly Channel<ChannelMessage> _messageChannel = Channel.CreateUnbounded<ChannelMessage>();
    private readonly Channel<AlertSignal> _alertChannel = Channel.CreateUnbounded<AlertSignal>();
    private McpClient? _client;

    // What replies go through: the client, and while it reconnects after a failed check, the one the check
    // was made on. A failed check says only that it was not answered in time; a busy server still takes
    // what the conversation says meanwhile.
    private ChannelReplies? _replies;

    // Every client given up after a failed check with a reply still on its way, and what ends all those
    // waits at once, with the run.
    private Task _lettingGo = Task.CompletedTask;
    private CancellationTokenSource _ending = new();

    // A household's own server's tunnel: set with the client, the same for the whole run.
    private ITunnelOpening? _opening;

    // The client for whatever starts something, which a paused tunnel has none for: nobody knows whether its
    // server will be back, and whoever asks has other channels. What continues something (a reply, an
    // approval, a settling, the poll) goes to _client itself, and waits.
    private McpClient? Startable => _opening is null or { IsConnected: true } ? _client : null;

    // What the far end offers, for this connection generation alone (ADR 0012). Tagged with the client it
    // came from rather than cleared when a generation ends: a probe in flight writes its answer whenever it
    // lands, and a later generation does not recognise it, where clearing a bare field leaves the old
    // server's tools in the new cache in one of the two orderings. Holding one disposed client is the cost.
    private ToolSet? _tools;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;

    // Who this connection is to the channel's inbox on every poll, and the last batch it received (0 before
    // the first): a batch whose answer never arrived is handed to it again on its next poll, a reconnect's
    // included, and one that did never twice. Per connection, never per process: a connection made afresh
    // is another poller. Read and written by the one pump that runs.
    private readonly string _poller = Guid.NewGuid().ToString("N");
    private long _received;

    public string ChannelId { get; } = channelId;

    public bool AttachOnly { get; } = attachOnly;

    // A household's own server's connection serves that household alone; a dialled one, every one.
    public ChannelHousehold Household { get; init; } = ChannelHousehold.Every;

    public bool HostsReviewCopies { get; init; }

    public bool ShowsReasoning { get; init; } = true;

    public bool ShowsToolCalls { get; init; }

    // Each household's own Lemonade box's models, sent with the catalog to a channel that shows people a
    // picker; null sends none. Read with the catalog, so a box gaining or losing a model re-registers.
    public Func<IReadOnlyDictionary<string, IReadOnlyList<PatchableModel>>>? HouseholdLemonadeModels { get; init; }

    public bool IsConnected => Startable is not null;

    public IChannelLink? Link => _replies is null ? null : _opening;

    public IAsyncEnumerable<ChannelMessage> Messages => _messageChannel.Reader.ReadAllAsync();

    public IAsyncEnumerable<AlertSignal> Alerts => _alertChannel.Reader.ReadAllAsync();

    // A URL dialled with this connection's own credential.
    public Task RunAsync(string endpoint, Func<IReadOnlyList<AgentCatalogEntry>> catalog, CancellationToken ct) =>
        RunAsync(McpServerEndpoint.Configured(endpoint, mcpSecret), catalog, ct);

    // Connect, register the catalog, watch health, reconnect, re-register, for as long as the token lives.
    // When it goes the connection lets go: a run that ended (the agent stopping, or the tunnel it was bound
    // to closing) is a channel not connected (ADR 0011), and the next run starts from nothing.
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
                    // Attachment capability is refreshed hourly from the model provider, and a model gaining
                    // image support reaches the channels without a restart this way.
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
        new() { Agents = agents, HouseholdLemonadeModels = HouseholdLemonadeModels?.Invoke() };

    // Value equality over a catalog whose members are lists, which records compare by reference. The wire
    // shape is the comparison that matters to the channel anyway.
    private static string Fingerprint(RegisterAgentsParams registration) =>
        JsonSerializer.Serialize(registration, ChannelProtocol.SerializerOptions);

    private async Task<bool> TryRegisterAgentsAsync(RegisterAgentsParams registration, CancellationToken ct)
    {
        try
        {
            await RegisterAsync(registration, ct);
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