using System.ComponentModel;
using Domain.Alerts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using McpChannelTelegram.Services;
using ModelContextProtocol.Server;

namespace McpChannelTelegram.McpTools;

// An alert ringing for one person, put in their private chat with the bot — whose id is their own
// Telegram id — with one Dismiss button, and sent again for as long as it rings (AlertReminders). It waits
// as long: their tap answers it, and the agent settles it or calls it off otherwise.
[McpServerToolType]
public sealed class OfferAlertTool
{
    [McpServerTool(Name = ChannelProtocol.OfferAlertTool)]
    [Description("Ring an alert in its person's Telegram private chat, until they dismiss it")]
    public static Task<string> McpRun(
        [Description("The alert's own id")] string alertId,
        [Description("The account it rings for")] Account owner,
        [Description("What the person is told")] string text,
        [Description("How long it rings")] TimeSpan ringsFor,
        IServiceProvider services,
        [Description("Whether it is a timer or an alarm")] AnnounceKind kind = AnnounceKind.Timer,
        [Description("The agent of the turn that set it")] string? agentId = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            new OfferAlertParams
            {
                AlertId = alertId,
                Owner = owner,
                Text = text,
                Kind = kind,
                AgentId = agentId,
                RingsFor = ringsFor
            },
            services, cancellationToken);

    public static async Task<string> RunAsync(OfferAlertParams p, IServiceProvider services, CancellationToken cancellationToken)
    {
        var router = services.GetRequiredService<ApprovalCallbackRouter>();
        var access = services.GetRequiredService<TelegramAccess>();
        var (cardId, dismissed) = router.RegisterAlert(access.AnswersFor(p.Owner), p.AlertId, p.Text, cancellationToken);

        // Beside the wait for their tap, which a send that hangs holds up no more than it holds up the answer.
        using var over = new CancellationTokenSource();
        var showing = ShowWhileItRingsAsync(p, cardId, router, access, services, over.Token);
        try
        {
            // It could not be shown just now, and nobody has a card to tap: the agent offers it again.
            await Task.WhenAny(dismissed, showing);
            if (showing.IsFaulted)
            {
                router.WithdrawAlert(cardId);
                await showing;
            }

            return await dismissed == ChannelProtocol.AlertDismissed ? ChannelProtocol.AlertDismissed : ChannelProtocol.NoAnswer;
        }
        finally
        {
            await over.CancelAsync();
        }
    }

    private static async Task ShowWhileItRingsAsync(
        OfferAlertParams p, string cardId, ApprovalCallbackRouter router, TelegramAccess access, IServiceProvider services,
        CancellationToken ringing)
    {
        // By their household's bot of the agent that set it, which is the chat the person talks in,
        // else by the first other bot of their household's, or the shared bot, they opened a chat with.
        // A person with no Telegram linked is shown nothing by any bot.
        var bots = services.GetRequiredService<BotRegistry>().BotsPreferring(p.Owner.TenantId, p.AgentId);
        var logger = services.GetRequiredService<ILogger<OfferAlertTool>>();
        var shown = false;
        try
        {
            await foreach (var _ in AlertReminders.While(p.RingsFor, services.GetRequiredService<TimeProvider>(), ringing))
            {
                try
                {
                    shown |= await PrivateChatOffer.ShowAsync(bots,
                        bot => router.ShowAlertInPrivateChatAsync(cardId, p.Owner, p.Text, bot, access, ringing));
                }
                catch (Exception ex) when (shown && !ringing.IsCancellationRequested)
                {
                    // The card before it is there to dismiss it by, and the next one may get through.
                    logger.LogWarning(ex, "Failed to send alert {AlertId} to its owner's Telegram again", p.AlertId);
                    continue;
                }

                if (!shown)
                {
                    router.WithdrawAlert(cardId);
                    return;
                }
            }
        }
        catch (Exception) when (ringing.IsCancellationRequested)
        {
        }
    }
}