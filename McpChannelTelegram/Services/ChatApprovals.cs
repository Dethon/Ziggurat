using Domain.Contracts;
using Domain.DTOs.Channel;

namespace McpChannelTelegram.Services;

// Whether the agent asks the sender before it runs what it would ask about, in this chat or forum thread
// (IApprovalWaivers). Telegram has no settings menu to keep the switch in, so /approvals says which it is,
// /approvals off waives them and /approvals on takes that back. Each person's own: in a group it covers the
// turns of whoever sent it.
public sealed class ChatApprovals(IApprovalWaivers waivers, ILogger<ChatApprovals> logger)
{
    public const string Command = "approvals";

    private const string Skipped =
        "Approvals are off for you here: what you ask for runs without asking you first. "
        + "Browsing a site logged in as you still asks. Send /approvals on to be asked again.";

    private const string Asked =
        "Approvals are on for you here: you are asked before a tool or command that needs your word. "
        + "Send /approvals off to skip them in this conversation.";

    // The answer to /approvals, with or without on or off after it.
    public async Task<string> AnswerAsync(string conversationId, Account person, string argument, CancellationToken ct)
    {
        try
        {
            switch (argument.ToLowerInvariant())
            {
                case "":
                    return await waivers.IsWaivedAsync(conversationId, person, ct) ? Skipped : Asked;
                case "off":
                    await waivers.SetAsync(conversationId, person, waived: true, ct);
                    return Skipped;
                case "on":
                    await waivers.SetAsync(conversationId, person, waived: false, ct);
                    return Asked;
                default:
                    return $"I don't know '/approvals {argument}'. Send /approvals off to skip approvals in this conversation, or /approvals on to be asked again.";
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read or set whether {UserId} is asked for approvals in {ConversationId}",
                person.UserId, conversationId);
            return "I can't read or change your approvals right now. Try again in a moment.";
        }
    }
}