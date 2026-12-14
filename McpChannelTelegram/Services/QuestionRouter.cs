using System.Collections.Concurrent;
using Domain.DTOs.Channel;
using McpChannelTelegram.Settings;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace McpChannelTelegram.Services;

// The model's questions for a turn's person that still wait in a chat (ask_question): each a message
// with a button per choice, answered by a tap on one or by what its asker writes there. Kept in
// memory under the question's whole-GUID id, as the approvals are: a restart drops them, and the
// agent reads its failed call as nobody having answered.
public sealed class QuestionRouter(QuestionSettings settings, TimeProvider time)
{
    // "ask:<32 hex>:<place>": a choice is named by its place among the choices, never its text, so
    // the longest is 38 of the 64 bytes Telegram allows a callback's data.
    private const string CallbackPrefix = "ask";

    private const int MessageLimit = 4096;
    private const int EchoedAnswerLength = 200;

    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private long _asked;

    // Shows the question and waits for its answer. Nobody answered when it was not answered in time,
    // when its turn was stopped (the call's token), and when it is asked twice under one id.
    public async Task<QuestionAnswer> AskAsync(
        AskQuestionParams p, ApprovalAnswerer mayAnswer, ITelegramBotClient botClient, CancellationToken ct)
    {
        var (chatId, threadId) = TelegramConversation.Resolve(p.ConversationId);
        var id = Guid.TryParseExact(p.QuestionId, "N", out _) ? p.QuestionId : Guid.NewGuid().ToString("N");
        var pending = new Pending(Interlocked.Increment(ref _asked), botClient, chatId, threadId, p.Choices, mayAnswer);
        if (!_pending.TryAdd(id, pending))
        {
            return new QuestionAnswer();
        }

        try
        {
            // Plain text, as the model wrote it: nothing in a question or an answer is markup here.
            // Sent whatever the call's token says, so a message that went out is always the one
            // edited when its turn is stopped.
            var sent = await botClient.SendMessage(
                chatId, p.Question, replyMarkup: KeyboardOf(id, p.Choices), messageThreadId: threadId,
                cancellationToken: CancellationToken.None);
            pending.MessageId = sent.MessageId;

            var (answer, outcome) = await WaitAsync(id, pending, ct);
            await SayOutcomeAsync(botClient, chatId, sent.MessageId, p.Question, outcome);
            return new QuestionAnswer { Answer = answer };
        }
        finally
        {
            // A question that could not be shown must not go on taking its asker's messages.
            _pending.TryRemove(id, out _);
        }
    }

    // Taking it out of the pending ones is what decides between an answer, the time running out and
    // the turn being stopped: whoever removes it ends it, and anybody later finds nothing to answer.
    private async Task<(string? Answer, string Outcome)> WaitAsync(string id, Pending pending, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(settings.Timeout, time);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            return Answered(await pending.Answer.WaitAsync(ended.Token));
        }
        catch (OperationCanceledException) when (_pending.TryRemove(id, out _))
        {
            return (null, ct.IsCancellationRequested ? "No longer asked" : "Not answered in time");
        }
        catch (OperationCanceledException)
        {
            return Answered(await pending.Answer);
        }
    }

    private static (string? Answer, string Outcome) Answered(string answer) =>
        (answer, $"Answered: {(answer.Length > EchoedAnswerLength ? answer[..EchoedAnswerLength] + "..." : answer)}");

    // The question stays, its buttons go, and what became of it is said under it. Best effort: the
    // message may be gone, and the call's answer never waits on Telegram taking an edit.
    private static async Task SayOutcomeAsync(
        ITelegramBotClient botClient, long chatId, int messageId, string question, string outcome)
    {
        var tail = $"\n\n{outcome}";
        try
        {
            await botClient.EditMessageText(
                chatId, messageId, question[..Math.Min(question.Length, MessageLimit - tail.Length)] + tail,
                cancellationToken: CancellationToken.None);
        }
        catch
        {
            // Best effort — message may have been deleted
        }
    }

    // False for a tap on some other keyboard. Everyone in a group sees the buttons; only whoever the
    // question was put to answers by them, and anyone else is told so while it keeps waiting.
    public async Task<bool> HandleCallbackQueryAsync(
        ITelegramBotClient botClient, CallbackQuery callbackQuery, CancellationToken cancellationToken)
    {
        if (callbackQuery.Data?.Split(':') is not [CallbackPrefix, var id, var place])
        {
            return false;
        }

        // Asked through another bot of the same chat: not this keyboard's question.
        var told = !_pending.TryGetValue(id, out var pending) || pending.Through != botClient
                   || !int.TryParse(place, out var index) || index < 0 || index >= pending.Choices.Count
            ? "This question is no longer asked"
            : await pending.MayAnswer.RefusalAsync(callbackQuery.From.Id, "This question isn't yours", cancellationToken)
              ?? (TryAnswer(id, pending.Choices[index]) ? null : "This question is no longer asked");

        await botClient.AnswerCallbackQuery(callbackQuery.Id, told, cancellationToken: cancellationToken);
        return true;
    }

    // Whether a message that addresses nobody in its group is still said to the bot: its sender's
    // reply to a question of their own that waits. Anybody else's reply to it, and one from somebody
    // who cannot be vouched for right now, is the plain group message it would be without a question.
    public async Task<bool> IsAnswerByReplyAsync(ITelegramBotClient through, Message message, CancellationToken ct) =>
        message.From is { } from && RepliedTo(through, message) is (_, var replied)
        && await replied.MayAnswer.RefusalAsync(from.Id, "", ct) is null;

    // Takes what a person wrote, or dictated, as the answer to a question of theirs that waits, and
    // says whether it was one: then it is the waiting call's result and never a turn of its own,
    // which would queue behind the very turn that waits for it. A reply to a question's message
    // answers that question; anything else answers the oldest one waiting in this conversation that
    // its sender may answer. A command is never an answer, so /cancel still stops the turn. A plain
    // message in a group addresses nobody and never gets here unless it is such a reply
    // (IsAnswerByReplyAsync): what reaches this is a private chat, a forum thread or a reply.
    //
    // Only a question asked through the bot the words were written to: a person's private chat is one
    // chat id on every bot, each numbering its own messages, so by the chat alone what they wrote to
    // another bot would answer this one's question.
    //
    // Told is what to say back when the words were neither taken nor a message to pass on: whoever
    // wrote them could not be checked just now, and as a turn they would queue behind the one waiting.
    public async Task<QuestionTaking> TryAnswerAsync(
        ITelegramBotClient through, Message message, string content, CancellationToken ct)
    {
        if (message.From is not { } from || content.Length == 0 || content.StartsWith('/'))
        {
            return QuestionTaking.NotAnAnswer;
        }

        IReadOnlyList<KeyValuePair<string, Pending>> candidates = RepliedTo(through, message) is { } replied
            ? [replied]
            : _pending
                // Only one already showing: nobody answers a question they have not been shown yet.
                .Where(kv => kv.Value.MessageId is not null && kv.Value.Through == through
                             && kv.Value.ChatId == message.Chat.Id && kv.Value.ThreadId == message.MessageThreadId)
                .OrderBy(kv => kv.Value.Order)
                .ToList();

        // One at a time and stopping at the first: each is asked of the accounts service, and only
        // one question takes these words.
        foreach (var (id, pending) in candidates)
        {
            switch (await pending.MayAnswer.RefusalAsync(from.Id, NotTheirs, ct))
            {
                case null when TryAnswer(id, content):
                    return QuestionTaking.Answered;
                case null or NotTheirs:
                    break;
                case var told:
                    return new QuestionTaking(false, told);
            }
        }

        return QuestionTaking.NotAnAnswer;
    }

    private const string NotTheirs = "";

    // The waiting question whose message this one replies to, named by the chat and the message's own
    // id rather than the conversation: Telegram may file a reply under a thread of its own.
    private KeyValuePair<string, Pending>? RepliedTo(ITelegramBotClient through, Message message) =>
        message.ReplyToMessage is { } to
        && _pending.FirstOrDefault(kv =>
                kv.Value.Through == through && kv.Value.ChatId == message.Chat.Id && kv.Value.MessageId == to.MessageId)
            is { Key: not null } replied
            ? replied
            : null;

    private bool TryAnswer(string id, string answer) =>
        _pending.TryRemove(id, out var pending) && pending.SetAnswer(answer);

    private static InlineKeyboardMarkup? KeyboardOf(string id, IReadOnlyList<string> choices) =>
        choices.Count == 0
            ? null
            : new InlineKeyboardMarkup(choices.Select((choice, place) =>
                new[] { InlineKeyboardButton.WithCallbackData(choice, $"{CallbackPrefix}:{id}:{place}") }));

    private sealed class Pending(
        long order, ITelegramBotClient through, long chatId, int? threadId, IReadOnlyList<string> choices, ApprovalAnswerer mayAnswer)
    {
        private readonly TaskCompletionSource<string> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Order => order;

        // The bot it was asked through, which is the one its answers come back through.
        public ITelegramBotClient Through => through;
        public long ChatId => chatId;
        public int? ThreadId => threadId;
        public IReadOnlyList<string> Choices => choices;
        public ApprovalAnswerer MayAnswer => mayAnswer;

        // Unknown until Telegram has taken the message; a reply can name it only after that.
        public int? MessageId { get; set; }

        public Task<string> Answer => _answer.Task;

        public bool SetAnswer(string answer) => _answer.TrySetResult(answer);
    }
}

// What became of words offered as a question's answer: taken, or not an answer (the message it always
// was), or neither, with what to tell whoever wrote them.
public sealed record QuestionTaking(bool Taken, string? Told = null)
{
    public static readonly QuestionTaking Answered = new(true);
    public static readonly QuestionTaking NotAnAnswer = new(false);
}