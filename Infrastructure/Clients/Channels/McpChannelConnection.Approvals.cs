using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Clients.Channels;

public sealed partial class McpChannelConnection
{
    public async Task<ToolApprovalResult?> AskApprovalAsync(ApprovalAsk ask, CancellationToken ct)
    {
        var client = RequireClient();
        // The turn's context rides as `_meta`: the channel needs whose question it is and whether it was
        // addressed to the local box, which is never put to a hosted judge.
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = ChannelProtocol.RequestApprovalTool,
            Arguments = Arguments(new RequestApprovalParams
            {
                ConversationId = ask.ConversationId,
                Requests = ask.Requests,
                ApprovalId = ask.ApprovalId
            }),
            Meta = ConversationContextMeta.Build(ask.Turn)
        }, ct);

        return ApprovalAnswer(result, ask);
    }

    // Null on every way of not being answered here: not connected, a channel that offers nothing (a
    // dual-role server, voice), a refused call. None of them is the person saying no.
    public async Task<ToolApprovalResult?> OfferApprovalAsync(ApprovalAsk ask, CancellationToken ct)
    {
        var client = Startable;
        if (client is null || ask.Asker is not { } asker
            || !await StartAsync(client, ChannelProtocol.OfferApprovalTool, ct))
        {
            return null;
        }

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = ChannelProtocol.OfferApprovalTool,
            Arguments = Arguments(new OfferApprovalParams
            {
                ApprovalId = ask.ApprovalId,
                ConversationId = ask.ConversationId,
                Asker = asker,
                AgentId = ask.Turn?.AgentId,
                Requests = ask.Requests
            }),
            Meta = ConversationContextMeta.Build(ask.Turn)
        }, ct);

        return ApprovalAnswer(result, ask);
    }

    // A channel that failed to put the question has not answered it, whether the turn asked it there or
    // offered it: its failure read as the person's refusal ends the question everywhere else too.
    private ToolApprovalResult? ApprovalAnswer(CallToolResult result, ApprovalAsk ask)
    {
        var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        if (result.IsError == true)
        {
            logger?.LogWarning(
                "Channel {ChannelId} failed to ask approval {ApprovalId}: {Error}", ChannelId, ask.ApprovalId, text);
            return null;
        }

        return ChannelProtocol.ParseApprovalAnswer(text);
    }

    public async Task SettleApprovalAsync(string approvalId, ToolApprovalResult result, CancellationToken ct)
    {
        var client = _client;
        if (client is null || !await OffersToolAsync(client, ChannelProtocol.SettleApprovalTool, ct))
        {
            return;
        }

        await client.CallToolAsync(
            ChannelProtocol.SettleApprovalTool,
            ChannelProtocol.ToArguments(new SettleApprovalParams { ApprovalId = approvalId, Result = result }),
            cancellationToken: ct);
    }

    // Null wherever nobody answered: not connected, a channel that asks no questions, a refused call, and
    // the channel's own "nobody answered" alike. None of them ends the turn; the model goes on unanswered.
    public async Task<string?> AskQuestionAsync(QuestionAsk ask, CancellationToken ct)
    {
        var client = _client;
        if (client is null || !await OffersToolAsync(client, ChannelProtocol.AskQuestionTool, ct))
        {
            return null;
        }

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = ChannelProtocol.AskQuestionTool,
            Arguments = Arguments(new AskQuestionParams
            {
                QuestionId = ask.QuestionId,
                ConversationId = ask.ConversationId,
                Question = ask.Question,
                Choices = ask.Choices
            }),
            Meta = ConversationContextMeta.Build(ask.Turn)
        }, ct);

        return result.IsError == true
            ? null
            : ReadAnswer(result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
    }

    // Whatever the page or the apps server says of a call is its answer, a failure's words among them; only a call that
    // reached neither throws.
    public async Task<string> CallPageToolAsync(CallPageToolParams call, CancellationToken ct)
    {
        var result = await RequireClient().CallToolAsync(
            ChannelProtocol.CallPageToolTool, ChannelProtocol.ToArguments(call), cancellationToken: ct);
        var said = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        return result.IsError == true
            ? throw new InvalidOperationException($"{ChannelProtocol.CallPageToolTool} was refused by {ChannelId}: {said}")
            : said ?? "";
    }

    private static string? ReadAnswer(string? text)
    {
        try
        {
            return string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize<QuestionAnswer>(text, ChannelProtocol.SerializerOptions)?.Answer;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Signed for nobody: an alert is no turn, and whom it is for is named in the offer, as an approval's
    // asker is.
    public async Task<AlertAnswer> OfferAlertAsync(OfferAlertParams offer, CancellationToken ct)
    {
        if (Startable is not { } client)
        {
            return AlertAnswer.NotNow;
        }

        if (!await StartAsync(client, ChannelProtocol.OfferAlertTool, ct))
        {
            return IsConnected ? AlertAnswer.NotDismissed : AlertAnswer.NotNow;
        }

        var result = await client.CallToolAsync(
            ChannelProtocol.OfferAlertTool,
            ChannelProtocol.ToArguments(offer),
            cancellationToken: ct);

        return result switch
        {
            { IsError: true } => AlertAnswer.NotNow,
            _ when result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text == ChannelProtocol.AlertDismissed =>
                AlertAnswer.Dismissed,
            _ => AlertAnswer.NotDismissed
        };
    }

    public async Task<bool> SettleAlertAsync(string alertId, bool dismissed, CancellationToken ct)
    {
        if (_client is not { } client)
        {
            return false;
        }

        if (!await OffersToolAsync(client, ChannelProtocol.SettleAlertTool, ct))
        {
            return true;
        }

        var result = await client.CallToolAsync(
            ChannelProtocol.SettleAlertTool,
            ChannelProtocol.ToArguments(new SettleAlertParams { AlertId = alertId, Dismissed = dismissed }),
            cancellationToken: ct);
        return result.IsError != true;
    }

    private static Dictionary<string, JsonElement> Arguments<T>(T value) =>
        ChannelProtocol.ToArguments(value).ToDictionary(a => a.Key, a => (JsonElement)a.Value!);
}