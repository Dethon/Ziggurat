using System.Net.Sockets;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Exceptions;

namespace McpChannelTelegram.Services;

// Whether the Telegram id behind a tap on a keyboard, or behind the words that answer a question, may
// answer it, asked as each comes: the asker's account, or a fire's household, is something only the
// accounts service can say.
public delegate Task<bool> ApprovalAnswerer(long telegramId, CancellationToken ct);

// Who answers what a turn asks its person, an approval and the model's own question alike.
public static class Answerers
{
    // Who may answer, read from the turn's context on this hop — whose principal is the call token's,
    // the one person the agent signed this call for, never a name the hop's own _meta claimed. A turn
    // acting for an account — a person's own message on any channel, or a fire whose delegation
    // verified as whoever wrote it — is that account's alone (TelegramAccess.AnswersFor). A fire that
    // names nobody was started by nobody's message, so any linked member of the household whose chat
    // it is: the person's own, for a private chat, or the one the group is bound to. Any other turn
    // naming nobody — no context, a call signed for nobody, a chat no household holds — is answered by
    // nobody: every tap is refused and the question times out unanswered.
    public static async Task<ApprovalAnswerer> OfTurnAsync(ConversationContext? turn, long chatId, TelegramAccess access)
    {
        if (Principal.Of(turn)?.Account is { } account)
        {
            return access.AnswersFor(account);
        }

        if (turn?.OriginKind is null || await access.ChatTenantAsync(chatId, CancellationToken.None) is not { } household)
        {
            return (_, _) => Task.FromResult(false);
        }

        return async (tapper, ct) => (await access.PersonAsync(tapper, ct))?.Account.TenantId == household;
    }

    // Null when this Telegram id may answer; otherwise what they are told instead, and the question
    // keeps waiting for whoever it was put to. Somebody the accounts service could not be asked about
    // is neither let through nor called a stranger, and is asked to come again.
    public static async Task<string?> RefusalAsync(
        this ApprovalAnswerer mayAnswer, long telegramId, string notYours, CancellationToken ct)
    {
        try
        {
            return await mayAnswer(telegramId, ct) ? null : notYours;
        }
        catch (HouseholdSuspendedException)
        {
            return TelegramGate.SuspendedAnswer;
        }
        catch (WebChatOffException)
        {
            return TelegramGate.WebChatOffAnswer;
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return "I can't check who you are right now. Try again in a moment.";
        }
    }
}