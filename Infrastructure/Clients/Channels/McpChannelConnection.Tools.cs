using ModelContextProtocol.Client;

namespace Infrastructure.Clients.Channels;

public sealed partial class McpChannelConnection
{
    private sealed record ToolSet(McpClient Owner, IReadOnlySet<string> Names);

    // Lock-free: two targets finding the set unfetched both ask, one extra round trip on a generation's first
    // turn. Matched against the caller's own client snapshot, since a probe can outlive its generation (_tools).
    private async Task<bool> OffersToolAsync(McpClient client, string toolName, CancellationToken ct)
    {
        var tools = _tools;
        if (tools is null || !ReferenceEquals(tools.Owner, client))
        {
            tools = new ToolSet(
                client,
                (await client.ListToolsAsync(cancellationToken: ct))
                    .Select(tool => tool.Name)
                    .ToHashSet(StringComparer.Ordinal));
            _tools = tools;
        }

        return tools.Names.Contains(toolName);
    }

    private async Task<bool> StartAsync(McpClient client, string toolName, CancellationToken ct)
    {
        try
        {
            return await UnlessDroppedAsync(asking => OffersToolAsync(client, toolName, asking), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    // Given up once the tunnel is known to have dropped: cancelled, though its caller's token is not.
    private async Task<T> UnlessDroppedAsync<T>(Func<CancellationToken, Task<T>> start, CancellationToken ct)
    {
        if (_opening is not { } opening)
        {
            return await start(ct);
        }

        using var starting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var started = start(starting.Token);
            if (await Task.WhenAny(started, opening.DroppedAsync(starting.Token)) != started)
            {
                await starting.CancelAsync();
            }

            return await started;
        }
        finally
        {
            // Also what ends the wait for a drop that never came.
            await starting.CancelAsync();
        }
    }
}