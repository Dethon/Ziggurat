using System.Text.Json;
using Domain.DTOs.Channel;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Clients.Channels;

public sealed partial class McpChannelConnection
{
    public async Task<string?> CreateConversationAsync(
        string agentId,
        string topicName,
        string sender,
        string? initialPrompt,
        string? address,
        string? existingConversationId,
        Principal? principal,
        bool group,
        string? turnKey,
        CancellationToken ct)
    {
        var client = Startable;
        if (client is null)
        {
            return null;
        }

        try
        {
            if (!await StartAsync(client, ChannelProtocol.CreateConversationTool, ct))
            {
                return null;
            }

            // The fan-out's other targets wait on this answer, so it is given up as soon as its tunnel is known
            // to have dropped, and what of it had not arrived is withdrawn.
            var result = await UnlessDroppedAsync(starting => client.CallToolAsync(
                ChannelProtocol.CreateConversationTool,
                new Dictionary<string, object?>
                {
                    ["agentId"] = agentId,
                    ["topicName"] = topicName,
                    ["sender"] = sender,
                    ["initialPrompt"] = initialPrompt,
                    ["address"] = address,
                    ["existingConversationId"] = existingConversationId,
                    ["principal"] = principal is null
                        ? null
                        : JsonSerializer.SerializeToElement(principal, ChannelProtocol.SerializerOptions),
                    ["group"] = group,
                    ["turnKey"] = turnKey
                },
                cancellationToken: starting).AsTask(), ct);

            // A rejected create (an unknown voice satellite) is IsError with the reason as content.
            if (result.IsError == true)
            {
                return null;
            }

            return result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        }
        catch (McpException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A reconnect disposing the client under it, or its tunnel dropping, cancels the transport's token,
            // not the caller's: not connected, which is null here (ADR 0011).
            return null;
        }
    }

    // Null on every way of not getting bytes: hydration turns each into the same placeholder. Signed for the
    // turn: a store keeping a household's files hands them only to a call acting for that household.
    public async Task<byte[]?> FetchAttachmentAsync(string attachmentId, ConversationContext? turn, CancellationToken ct)
    {
        var client = _client;
        if (client is null)
        {
            return null;
        }

        try
        {
            if (!await OffersToolAsync(client, ChannelProtocol.FetchAttachmentTool, ct))
            {
                return null;
            }

            var result = await client.CallToolAsync(new CallToolRequestParams
            {
                Name = ChannelProtocol.FetchAttachmentTool,
                Arguments = new Dictionary<string, JsonElement> { ["attachmentId"] = JsonSerializer.SerializeToElement(attachmentId) },
                Meta = ConversationContextMeta.Build(turn)
            }, ct);

            if (result.IsError == true)
            {
                logger?.LogWarning(
                    "Channel {ChannelId} refused to hand over attachment {AttachmentId}",
                    ChannelId, attachmentId);
                return null;
            }

            var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
            return string.IsNullOrWhiteSpace(text) ? null : Convert.FromBase64String(text);
        }
        catch (Exception ex) when (ex is McpException or ObjectDisposedException or FormatException)
        {
            logger?.LogWarning(ex,
                "Fetching attachment {AttachmentId} from channel {ChannelId} failed",
                attachmentId, ChannelId);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A reconnect disposed the client under the call: not connected, so a missing file.
            return null;
        }
    }

    public async Task<bool> TakesFilesAsync(CancellationToken ct) =>
        _client is { } client
        && ((ShowsToolCalls && ShowsToolResults && await OffersToolAsync(client, ChannelProtocol.StoreAttachmentTool, ct))
            || await OffersToolAsync(client, ChannelProtocol.SendFileTool, ct));

    // Said once more to the connection after this one where this is gone, or goes meanwhile: nothing else tells the pages,
    // whose own connections the agent's says nothing about. Long enough for a lost one to be noticed and dialled again.
    public async Task SettleStopAsync(string conversationId, string? agentId, CancellationToken ct)
    {
        var next = NextConnection;
        if (_client is { } client)
        {
            try
            {
                await SettleStopAsync(client, conversationId, agentId, ct);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger?.LogDebug(ex, "Channel {ChannelId} went away as a stop was settled with it", ChannelId);
            }
        }

        await next.WaitAsync(2 * (healthCheckInterval ?? HealthCheckInterval), ct);
        await SettleStopAsync(RequireClient(), conversationId, agentId, ct);
    }

    private async Task SettleStopAsync(McpClient client, string conversationId, string? agentId, CancellationToken ct)
    {
        if (!await OffersToolAsync(client, ChannelProtocol.SettleStopTool, ct))
        {
            return;
        }

        var result = await client.CallToolAsync(
            ChannelProtocol.SettleStopTool,
            new Dictionary<string, object?> { ["conversationId"] = conversationId, ["agentId"] = agentId },
            cancellationToken: ct);

        if (result.IsError == true)
        {
            logger?.LogWarning(
                "Channel {ChannelId} refused the end of a stop in {ConversationId}: {Reason}",
                ChannelId, conversationId, result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        }
    }

    // False wherever the file did not arrive: not connected, a channel that sends none, a refused call.
    public async Task<bool> SendFileAsync(string conversationId, AttachmentReference file, byte[] bytes, CancellationToken ct)
    {
        var client = _client;
        if (client is null || !await OffersToolAsync(client, ChannelProtocol.SendFileTool, ct))
        {
            return false;
        }

        var result = await client.CallToolAsync(
            ChannelProtocol.SendFileTool,
            new Dictionary<string, object?>
            {
                ["conversationId"] = conversationId,
                ["fileName"] = file.FileName,
                ["mediaType"] = file.MediaType,
                ["content"] = Convert.ToBase64String(bytes)
            },
            cancellationToken: ct);

        if (result.IsError == true)
        {
            logger?.LogWarning(
                "Channel {ChannelId} refused the file {FileName}: {Reason}",
                ChannelId, file.FileName, result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        }

        return result.IsError != true;
    }

    public async Task<bool> StoreAttachmentAsync(
        string conversationId, AttachmentReference attachment, byte[] bytes, CancellationToken ct)
    {
        var client = _client;
        if (client is null)
        {
            return false;
        }

        try
        {
            if (!await OffersToolAsync(client, ChannelProtocol.StoreAttachmentTool, ct))
            {
                return false;
            }

            var result = await client.CallToolAsync(
                ChannelProtocol.StoreAttachmentTool,
                new Dictionary<string, object?>
                {
                    ["conversationId"] = conversationId,
                    ["attachmentId"] = attachment.Id,
                    ["fileName"] = attachment.FileName,
                    ["mediaType"] = attachment.MediaType,
                    ["content"] = Convert.ToBase64String(bytes)
                },
                cancellationToken: ct);

            if (result.IsError == true)
            {
                logger?.LogWarning(
                    "Channel {ChannelId} refused to keep attachment {AttachmentId}: {Reason}",
                    ChannelId, attachment.Id, result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is McpException or ObjectDisposedException)
        {
            logger?.LogWarning(ex,
                "Keeping attachment {AttachmentId} on channel {ChannelId} failed",
                attachment.Id, ChannelId);
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A reconnect disposed the client under the call: not connected, so not kept.
            return false;
        }
    }
}