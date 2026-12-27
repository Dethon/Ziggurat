using System.Runtime.ExceptionServices;
using Telegram.Bot;
using Telegram.Bot.Exceptions;

namespace McpChannelTelegram.Services;

// Whatever is put to a person unprompted — an alert, a question another channel asked — goes to their
// private chat by the first bot that can write there, in the order BotRegistry.BotsPreferring gives:
// a bot cannot write first to someone who never opened a chat with it. False when none ever could. Anything else that
// kept it from them, as Telegram failing or an accounts service that cannot say which chat is theirs, may be gone at
// the next try, and throws.
public static class PrivateChatOffer
{
    public static async Task<bool> ShowAsync(
        IReadOnlyList<ITelegramBotClient> bots, Func<ITelegramBotClient, Task<bool>> show)
    {
        ApiRequestException? notNow = null;

        // A loop, since the next bot is tried only when this one did not get through, and an outage ends the walk.
        foreach (var bot in bots)
        {
            try
            {
                return await show(bot);
            }
            catch (ApiRequestException refused) when (refused.ErrorCode is 400 or 403)
            {
                // Never opened a chat with this bot, or blocked it; the next may have one.
            }
            catch (ApiRequestException held)
            {
                // Telegram's own trouble, or this bot held back for writing too much; the next may get through.
                notNow = held;
            }
        }

        if (notNow is not null)
        {
            ExceptionDispatchInfo.Throw(notNow);
        }

        return false;
    }
}