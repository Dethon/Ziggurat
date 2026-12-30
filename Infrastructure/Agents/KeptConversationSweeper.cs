using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Domain.Agents;
using Domain.Channels;
using Domain.DTOs.Channel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Agents;

// A server the sweep may ask, dialled as the agent dials it and signed for nobody. Household: the one whose
// own it is, whatever it names itself; none for a server the deployment runs for every household, which
// says whose each conversation is. Recoverable: what it removes can be had back.
public sealed record KeptServer(
    string? Household, string Name, Func<CancellationToken, Task<McpClient>> ConnectAsync, bool Home = false, bool Recoverable = false);

// Removes what servers keep of conversations that are gone: asks each server that
// offers the sweep's tools which conversations it keeps anything of, has KeptConversationSweep say
// which of them are gone, and has the server drop those. Only the agent knows which conversations
// exist, so only it can start this; the server never decides.
//
// Every so often, and soon after anything says a conversation was deleted (SweepSoon), which is a
// reason to look and never proof: the same questions are asked either way. A server that cannot
// be reached, or that fails part-way, is left for the next sweep.
public sealed class KeptConversationSweeper(
    Func<IReadOnlyList<KeptServer>> servers,
    KeptConversationSweep sweep,
    Func<KeptServer, string, CancellationToken, Task<IReadOnlySet<string>>> agentsOf,
    Func<string, CancellationToken, Task<IReadOnlyList<ConversationRef>?>> namedByDelegations,
    TimeProvider time,
    ILogger<KeptConversationSweeper> logger) : BackgroundService
{
    private static readonly TimeSpan _every = TimeSpan.FromHours(6);
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    // One pending look is enough however many deletions asked for it.
    private readonly Channel<byte> _soon = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    // Conversations said to be deleted whose look may have come too soon: the stop that goes with a
    // deletion takes its own way through the agent, and while the group it stops is still ending
    // the conversation reads as running here. Looked at again when that group has ended.
    private readonly ConcurrentDictionary<string, byte> _saidGone = new(StringComparer.Ordinal);

    public void SweepSoon() => _soon.Writer.TryWrite(0);

    public void SaidGone(string conversationId)
    {
        _saidGone[conversationId] = 0;
        SweepSoon();
    }

    public void Ended(AgentKey group)
    {
        if (_saidGone.TryRemove(group.ConversationId, out _))
        {
            SweepSoon();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var due = Task.Delay(_every, time, waiting.Token);
                if (await Task.WhenAny(due, _soon.Reader.ReadAsync(waiting.Token).AsTask()) == due)
                {
                    // Whatever a deletion left waiting has been waiting six hours; this look is its last.
                    _saidGone.Clear();
                }

                await waiting.CancelAsync();
                stoppingToken.ThrowIfCancellationRequested();
                await SweepAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<int> SweepAsync(CancellationToken ct) =>
        (await Task.WhenAll(servers().Select(server => SweepAsync(server, ct)))).Sum();

    private async Task<int> SweepAsync(KeptServer server, CancellationToken ct)
    {
        try
        {
            await using var client = await server.ConnectAsync(ct);
            if ((await client.ListToolsAsync(cancellationToken: ct)).All(t => t.Name != ChannelProtocol.ListKeptConversationsTool))
            {
                return 0;
            }

            var kept = JsonSerializer.Deserialize<List<Kept>>(
                Said(await client.CallToolAsync(ChannelProtocol.ListKeptConversationsTool, cancellationToken: ct)), _json) ?? [];
            var removed = 0;
            foreach (var household in kept.GroupBy(k => server.Household ?? k.Household))
            {
                removed += household.Key is { } named ? await SweepAsync(client, server, named, [.. household], ct) : 0;
            }

            return removed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            NotSwept(server, server.Household, ex);
            return 0;
        }
    }

    // One household's of what a server keeps, so that one that cannot be read holds up no other's.
    private async Task<int> SweepAsync(
        McpClient client, KeptServer server, string household, IReadOnlyList<Kept> kept, CancellationToken ct)
    {
        try
        {
            var gone = await sweep.GoneAsync(
                [.. kept.Select(k => new ConversationRef(k.AgentId, k.ConversationId))],
                server.Recoverable,
                await agentsOf(server, household, ct),
                asked => namedByDelegations(household, asked),
                ct);
            foreach (var conversation in gone)
            {
                var named = new Dictionary<string, object?> { ["agentId"] = conversation.AgentId, ["conversationId"] = conversation.ConversationId };
                // Only to a server that says whose each is: a household's own may be of a version that takes none.
                if (server.Household is null)
                {
                    named["household"] = household;
                }

                Said(await client.CallToolAsync(ChannelProtocol.DropConversationTool, named, cancellationToken: ct));
                logger.LogInformation(
                    "Removed what {Server} of household {Household} kept of {AgentId}'s conversation {ConversationId}, which is gone",
                    server.Name, household, conversation.AgentId, conversation.ConversationId);
            }

            return gone.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            NotSwept(server, household, ex);
            return 0;
        }
    }

    private void NotSwept(KeptServer server, string? household, Exception why) =>
        logger.LogWarning(
            "What {Server} of household {Household} keeps of gone conversations was not swept: {Error}",
            server.Name, household ?? "every one", why.Message);

    // A refusal comes back as a result, not a throw: read as one, so nothing is parsed out of it.
    private static string Said(CallToolResult result)
    {
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        return result.IsError == true || text.StartsWith("refused", StringComparison.Ordinal)
            ? throw new InvalidOperationException(text)
            : text;
    }

    private sealed record Kept(string AgentId, string ConversationId, string? Household = null);
}