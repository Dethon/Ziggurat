using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Channel;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Agents.Mcp;

// The list a server that offers it answers (DelegationStoreTools), null where it refused.
public static class KeptDelegations
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    public static async Task<IReadOnlyList<StoredDelegation>?> ListAsync(McpClient client, CancellationToken ct)
    {
        var answer = await client.CallToolAsync(ChannelProtocol.ListDelegationsTool, cancellationToken: ct);
        return answer.IsError == true || answer.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text is not { } text
            ? null
            : JsonSerializer.Deserialize<List<StoredDelegation>>(text, _json);
    }
}