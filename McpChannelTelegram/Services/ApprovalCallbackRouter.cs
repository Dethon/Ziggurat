using System.Collections.Concurrent;
using System.Text;
using Domain.Channels;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace McpChannelTelegram.Services;

// Every keyboard a person answers by tapping: an approval's buttons, and a ringing alert's one
// Dismiss. Both are kept by their whole-GUID id with every copy shown, so an answer — here or on
// another channel — edits them all.
public sealed class ApprovalCallbackRouter
{
    private const string ApproveCallbackPrefix = "tool_approve:";
    private const string AlwaysCallbackPrefix = "tool_always:";
    private const string WaiveCallbackPrefix = "tool_waive:";
    private const string RejectCallbackPrefix = "tool_reject:";
    private const string DismissCallbackPrefix = "alert_dismiss:";

    private const string WaivedAnswer = "approved_for_conversation";

    private readonly ConcurrentDictionary<string, ApprovalWaiter> _pending = new();

    public (string ApprovalId, Task<string> ResultTask) RegisterApproval(
        TimeSpan timeout, IReadOnlySet<long> answerers, CancellationToken cancellationToken) =>
        RegisterApproval(timeout, (tapper, _) => Task.FromResult(answerers.Contains(tapper)), cancellationToken);

    // The question keeps the id the agent gave it, so it can be settled by it; one asked without an id
    // mints its own.
    public (string ApprovalId, Task<string> ResultTask) RegisterApproval(
        TimeSpan timeout, ApprovalAnswerer mayAnswer, CancellationToken cancellationToken, string? approvalId = null)
    {
        var waiter = new ApprovalWaiter(timeout, mayAnswer, cancellationToken);
        // The whole GUID, not a prefix of it: 32 hex characters behind the longest prefix
        // ("tool_always:") is 44 bytes, inside the 64 Telegram allows a callback's data.
        var id = approvalId is not null && Guid.TryParseExact(approvalId, "N", out _) && _pending.TryAdd(approvalId, waiter)
            ? approvalId
            : Mint(waiter);

        var resultTask = WaitAndCleanupAsync(id, waiter);
        return (id, resultTask);
    }

    // A ringing alert's card for one of its people, dismissed by their tap alone and waiting for as long as it
    // rings: the agent settles it or calls it off. Under an id of its own, beside the approvals: the alert has one
    // for all its people, each with a card.
    public (string CardId, Task<string> ResultTask) RegisterAlert(
        ApprovalAnswerer mayDismiss, string alertId, string text, CancellationToken cancellationToken)
    {
        var waiter = new ApprovalWaiter(Timeout.InfiniteTimeSpan, mayDismiss, cancellationToken) { Alert = new RungAlert(alertId, text) };
        var id = Mint(waiter);
        return (id, WaitAndCleanupAsync(id, waiter));
    }

    // One that reached nobody.
    public void WithdrawAlert(string cardId)
    {
        if (_pending.TryRemove(cardId, out var waiter))
        {
            waiter.SetResult(ChannelProtocol.NoAnswer);
        }
    }

    // The alert in its owner's private chat with this bot, with its one button, in place of the message that
    // showed it before: only a new one sounds, and the chat holds one card. False for a person who linked no
    // Telegram; a chat they never opened with this bot throws.
    public async Task<bool> ShowAlertInPrivateChatAsync(
        string cardId, Account owner, string text, ITelegramBotClient botClient, TelegramAccess access,
        CancellationToken ct)
    {
        if (await access.PrivateChatOfAsync(owner, ct) is not { } privateChat)
        {
            return false;
        }

        if (!_pending.TryGetValue(cardId, out var card))
        {
            return true;
        }

        var before = card.ShownMessages;
        var sent = await botClient.SendMessage(
            privateChat, $"\u23f0 <b>{HtmlEncode(text)}</b>", ParseMode.Html,
            replyMarkup: new InlineKeyboardMarkup(
                [[InlineKeyboardButton.WithCallbackData("Dismiss", $"{DismissCallbackPrefix}{cardId}")]]),
            cancellationToken: CancellationToken.None);
        await ShownAsync(card, new ShownMessage(botClient, privateChat, sent.MessageId));
        await Task.WhenAll(before.Select(message => TakeAwayAsync(card, message)));
        return true;
    }

    // One Telegram will not take away stays with the others, and says with them what became of the alert.
    private static async Task TakeAwayAsync(ApprovalWaiter card, ShownMessage message)
    {
        try
        {
            await message.BotClient.DeleteMessage(message.ChatId, message.MessageId, CancellationToken.None);
            card.TakenAway(message);
        }
        catch (RequestException)
        {
        }
    }

    // It ended elsewhere — dismissed on another channel, by another of its people or with ./dismiss, or rung out —
    // so every copy of every card says which and offers its button no more.
    public Task SettleAlertAsync(string alertId, bool dismissed, CancellationToken cancellationToken) =>
        Task.WhenAll(_pending
            .Where(entry => entry.Value.Alert?.AlertId == alertId)
            .Where(entry => _pending.TryRemove(entry))
            .Select(entry =>
            {
                entry.Value.SetResult(ChannelProtocol.NoAnswer);
                return EditAllAsync(entry.Value, EndedAlertLine(entry.Value.Alert!, dismissed), cancellationToken);
            }));

    // Plain text, as every edit is (EditAllAsync).
    private static string EndedAlertLine(RungAlert alert, bool dismissed) =>
        $"\u23f0 {alert.Text} \u2014 {(dismissed ? "dismissed" : "stopped ringing")}";

    private string Mint(ApprovalWaiter waiter)
    {
        var approvalId = Guid.NewGuid().ToString("N");
        _pending[approvalId] = waiter;
        return approvalId;
    }

    // Where the question is showing, so an answer — here or elsewhere — reaches every copy of it.
    public void Shown(string approvalId, ITelegramBotClient botClient, long chatId, int messageId)
    {
        if (_pending.TryGetValue(approvalId, out var waiter))
        {
            waiter.Shown(new ShownMessage(botClient, chatId, messageId));
        }
    }

    // A copy that was on its way as the others were told what became of it is told too, or it would keep a button
    // nobody waits on.
    private static Task ShownAsync(ApprovalWaiter waiter, ShownMessage message)
    {
        waiter.Shown(message);
        return waiter.Outcome is { } outcome ? EditAsync(message, outcome, CancellationToken.None) : Task.CompletedTask;
    }

    // The question put in its asker's private chat with the bot, whose id is their own Telegram id,
    // on the same keyboard, and kept with its other copies: where a group's question reaches its asker
    // alone, and where another channel's is offered to them. False for a person who linked no Telegram;
    // a chat the person never opened with this bot, or an accounts service that could not say which it
    // is, throws, for each caller to weigh. Sent whatever the call's token says, so a copy that went
    // out is always recorded for the answer to edit.
    public async Task<bool> ShowInPrivateChatAsync(
        string approvalId, Account asker, IReadOnlyList<ToolApprovalRequest> requests, ITelegramBotClient botClient,
        TelegramAccess access, CancellationToken ct)
    {
        if (await access.PrivateChatOfAsync(asker, ct) is not { } privateChat)
        {
            return false;
        }

        if (!_pending.TryGetValue(approvalId, out var waiter))
        {
            return true;
        }

        var sent = await botClient.SendMessage(
            privateChat, FormatApprovalMessage(requests), ParseMode.Html,
            replyMarkup: CreateApprovalKeyboard(approvalId, asker, requests, askedHere: false),
            cancellationToken: CancellationToken.None);
        await ShownAsync(waiter, new ShownMessage(botClient, privateChat, sent.MessageId));
        return true;
    }

    // Answered on another of the asker's channels: every copy says so and asks nothing more, and the
    // question here is no answer. What the answer was is the other channel's to show, except where nobody gave
    // one: the asker's waiver let it through.
    public async Task SettleAsync(string approvalId, ToolApprovalResult result, CancellationToken cancellationToken)
    {
        if (!_pending.TryRemove(approvalId, out var waiter))
        {
            return;
        }

        waiter.SetResult(ChannelProtocol.NoAnswer);
        await EditAllAsync(
            waiter,
            result is ToolApprovalResult.AutoApproved ? "\u2705 Approved: approvals are skipped in the conversation that asked" : "Answered elsewhere",
            cancellationToken);
    }

    public async Task<bool> HandleCallbackQueryAsync(
        ITelegramBotClient botClient,
        CallbackQuery callbackQuery,
        CancellationToken cancellationToken)
    {
        var data = callbackQuery.Data;
        if (string.IsNullOrEmpty(data))
        {
            return false;
        }

        string? approvalId;
        string result;

        if (data.StartsWith(ApproveCallbackPrefix, StringComparison.Ordinal))
        {
            approvalId = data[ApproveCallbackPrefix.Length..];
            result = "approved";
        }
        else if (data.StartsWith(AlwaysCallbackPrefix, StringComparison.Ordinal))
        {
            approvalId = data[AlwaysCallbackPrefix.Length..];
            result = "approved_and_remember";
        }
        else if (data.StartsWith(WaiveCallbackPrefix, StringComparison.Ordinal))
        {
            approvalId = data[WaiveCallbackPrefix.Length..];
            result = WaivedAnswer;
        }
        else if (data.StartsWith(RejectCallbackPrefix, StringComparison.Ordinal))
        {
            approvalId = data[RejectCallbackPrefix.Length..];
            result = "denied";
        }
        else if (data.StartsWith(DismissCallbackPrefix, StringComparison.Ordinal))
        {
            approvalId = data[DismissCallbackPrefix.Length..];
            result = ChannelProtocol.AlertDismissed;
        }
        else
        {
            return false;
        }

        if (!_pending.TryGetValue(approvalId, out var waiter))
        {
            return await OverAsync(botClient, callbackQuery, result, cancellationToken);
        }

        // Everyone in a group chat sees the keyboard; only the people the approval was put to may
        // answer it. Anyone else is told so, and the approval keeps waiting for one of them. A tap
        // the accounts service could not be asked about is neither, and is asked to come again.
        if (await waiter.MayAnswer.RefusalAsync(
                callbackQuery.From.Id,
                waiter.Alert is null ? "This approval isn't yours" : "This alert isn't yours",
                cancellationToken) is { } refusal)
        {
            await botClient.AnswerCallbackQuery(callbackQuery.Id, refusal, cancellationToken: cancellationToken);
            return true;
        }

        // Settled while the tapper was being looked up: what it came to is said already, and this tap is no part of it.
        if (!waiter.SetResult(result))
        {
            return await OverAsync(botClient, callbackQuery, result, cancellationToken);
        }

        if (callbackQuery.Message is not null)
        {
            waiter.Shown(new ShownMessage(botClient, callbackQuery.Message.Chat.Id, callbackQuery.Message.MessageId));
        }

        // Said alike in every copy, one of which may be in another chat than the conversation's.
        var answered = result switch
        {
            "denied" => "\u274c Rejected",
            WaivedAnswer => "\u2705 Approved. Approvals are now skipped in the conversation that asked",
            _ => "\u2705 Approved"
        };
        var (told, outcome) = waiter.Alert is { } alert
            ? ("Dismissed", EndedAlertLine(alert, dismissed: true))
            : (answered, answered);
        try
        {
            await botClient.AnswerCallbackQuery(callbackQuery.Id, told, cancellationToken: cancellationToken);
        }
        finally
        {
            // Every copy, the group's and the private chat's, says what it was, whatever became of the answer:
            // Telegram takes none to a tap that waited too long, though the tap counted.
            await EditAllAsync(waiter, outcome, cancellationToken);
        }

        return true;
    }

    private static async Task<bool> OverAsync(
        ITelegramBotClient botClient, CallbackQuery callbackQuery, string tapped, CancellationToken cancellationToken)
    {
        await botClient.AnswerCallbackQuery(
            callbackQuery.Id,
            tapped == ChannelProtocol.AlertDismissed ? "This alert is over." : "This approval request has expired.",
            cancellationToken: cancellationToken);
        return true;
    }

    private static Task EditAllAsync(ApprovalWaiter waiter, string text, CancellationToken cancellationToken)
    {
        waiter.Outcome = text;
        return Task.WhenAll(waiter.ShownMessages.Select(shown => EditAsync(shown, text, cancellationToken)));
    }

    private static async Task EditAsync(ShownMessage shown, string text, CancellationToken cancellationToken)
    {
        try
        {
            await shown.BotClient.EditMessageText(shown.ChatId, shown.MessageId, text, cancellationToken: cancellationToken);
        }
        catch
        {
            // Best effort — message may have been deleted
        }
    }

    // Telegram refuses a message of over 4,096 characters, its tags not counted: this many are what a call would do, and
    // the rest is for the lines around it.
    private const int MostPreviewCharacters = 3500;

    // The question as both of its senders put it: the group or chat that asked, and a private chat it is
    // offered or copied to. A group's copy is read by everyone in it, so its reason speaks of the person
    // who asked rather than of "you".
    public static string FormatApprovalMessage(IReadOnlyList<ToolApprovalRequest> requests, bool group = false)
    {
        var sb = new StringBuilder();
        var toolNames = string.Join(", ", requests.Select(r => r.ToolName.Split("__").Last()));
        sb.AppendLine($"<b>🔧 Approval Required:</b> <code>{HtmlEncode(toolNames)}</code>");

        foreach (var request in requests)
        {
            if (request.Shows is { } shows)
            {
                AppendPreview(sb, shows.Within(MostPreviewCharacters / requests.Count));
                continue;
            }

            if (request.Arguments.Count == 0)
            {
                continue;
            }

            var details = new StringBuilder();
            foreach (var (key, value) in request.Arguments)
            {
                var formatted = value?.ToString()?.Replace("\n", " ") ?? "null";
                if (formatted.Length > 100)
                {
                    formatted = formatted[..100] + "...";
                }

                details.AppendLine($"<i>{HtmlEncode(key)}:</i> {HtmlEncode(formatted)}");
            }

            sb.AppendLine($"<blockquote expandable>{details.ToString().TrimEnd()}</blockquote>");
        }

        // Why the exec screen put this to the person, last so it sits right above the keyboard.
        IReadOnlyList<string> codes = [.. requests.SelectMany(r => r.Screen ?? []).Distinct()];
        var reason = group ? ExecScreenReasons.EnglishForOthers(codes) : ExecScreenReasons.English(codes);
        if (reason is not null)
        {
            sb.AppendLine($"<i>Why you're asked: {HtmlEncode(reason)}</i>");
        }

        return sb.ToString().TrimEnd();
    }

    // Its lines are kept, unlike an argument's: it is read to be agreed to.
    private static void AppendPreview(StringBuilder sb, CallPreview shows)
    {
        sb.AppendLine($"<b>{HtmlEncode(shows.Does)}</b>");
        foreach (var fact in shows.Facts)
        {
            sb.AppendLine($"<i>{HtmlEncode(fact.Name)}:</i> {HtmlEncode(fact.Value)}");
        }

        if (shows.Text is { Length: > 0 } text)
        {
            sb.AppendLine($"<blockquote>{HtmlEncode(text)}</blockquote>");
        }

        if (shows.LeftOut > 0)
        {
            sb.AppendLine($"<i>{CallPreview.NotShown(shows.LeftOut)}</i>");
        }
    }

    private static string HtmlEncode(string text)
    {
        return text
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;");
    }

    // askedHere: whether the chat it is shown in is the conversation that asked, or its asker's private chat shown a
    // copy or an offer. The last button answers for more than the question, so it has a row of its own; it is there
    // for a waiver's question alone, since one is somebody's and never covers a call as them on a site, nor one asked
    // about each time, which is not remembered either.
    public static InlineKeyboardMarkup CreateApprovalKeyboard(
        string approvalId, Account? asker, IReadOnlyList<ToolApprovalRequest> requests, bool askedHere)
    {
        IReadOnlyList<InlineKeyboardButton[]> waives = asker is null || !requests.All(r => r.IsWaivable)
            ? []
            :
            [
                [
                    InlineKeyboardButton.WithCallbackData(
                        $"\u23e9 Everything in {(askedHere ? "this" : "that")} conversation", $"{WaiveCallbackPrefix}{approvalId}")
                ]
            ];
        IReadOnlyList<InlineKeyboardButton> always = requests.All(r => r.IsRememberable)
            ? [InlineKeyboardButton.WithCallbackData("\ud83d\udd01 Always", $"{AlwaysCallbackPrefix}{approvalId}")]
            : [];
        return new InlineKeyboardMarkup(
        [
            [
                InlineKeyboardButton.WithCallbackData("\u2705 Approve", $"{ApproveCallbackPrefix}{approvalId}"),
                .. always,
                InlineKeyboardButton.WithCallbackData("\u274c Reject", $"{RejectCallbackPrefix}{approvalId}")
            ],
            .. waives
        ]);
    }

    private async Task<string> WaitAndCleanupAsync(string approvalId, ApprovalWaiter waiter)
    {
        try
        {
            return await waiter.Task;
        }
        catch (OperationCanceledException)
        {
            // Nobody answered: the copies must stop asking, or a keyboard that looks live stays in the
            // chat and the person is told nothing.
            if (_pending.TryRemove(approvalId, out _))
            {
                await EditAllAsync(waiter,
                    waiter.Alert is { } alert ? EndedAlertLine(alert, dismissed: false)
                    : waiter.TimedOut ? "\u231b Not answered in time, so it was not run"
                    : "This question is no longer asked",
                    CancellationToken.None);
            }

            return "denied";
        }
        finally
        {
            _pending.TryRemove(approvalId, out _);
            waiter.Dispose();
        }
    }

    private sealed record RungAlert(string AlertId, string Text);

    private sealed record ShownMessage(ITelegramBotClient BotClient, long ChatId, int MessageId);

    private sealed class ApprovalWaiter : IDisposable
    {
        private readonly TaskCompletionSource<string> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _timeoutCts;
        private readonly CancellationTokenSource _linkedCts;
        private readonly CancellationTokenRegistration _registration;

        public ApprovalWaiter(
            TimeSpan timeout, ApprovalAnswerer mayAnswer, CancellationToken cancellationToken)
        {
            MayAnswer = mayAnswer;
            _timeoutCts = new CancellationTokenSource(timeout);
            _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timeoutCts.Token);
            _registration = _linkedCts.Token.Register(() => _tcs.TrySetCanceled(_linkedCts.Token));
        }

        public ApprovalAnswerer MayAnswer { get; }

        public bool TimedOut => _timeoutCts.IsCancellationRequested;

        // The alert a card is of; null on an approval.
        public RungAlert? Alert { get; init; }

        public Task<string> Task => _tcs.Task;

        // What its copies were told became of it; null while it waits.
        private volatile string? _outcome;

        public string? Outcome
        {
            get => _outcome;
            set => _outcome = value;
        }

        private readonly ConcurrentDictionary<(long, int), ShownMessage> _shown = new();

        public IReadOnlyList<ShownMessage> ShownMessages => [.. _shown.Values];

        public void Shown(ShownMessage message) => _shown.TryAdd((message.ChatId, message.MessageId), message);

        public void TakenAway(ShownMessage message) => _shown.TryRemove((message.ChatId, message.MessageId), out _);

        // False where it was settled, or ran out, before.
        public bool SetResult(string result) => _tcs.TrySetResult(result);

        public void Dispose()
        {
            _registration.Dispose();
            _linkedCts.Dispose();
            _timeoutCts.Dispose();
        }
    }
}