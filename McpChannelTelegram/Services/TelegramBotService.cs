using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Mcp.Hosting;
using McpChannelTelegram.Settings;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace McpChannelTelegram.Services;

// The pump, and nothing more: it keeps a poller on every bot and hands each update on. The album
// buffer beside it owns the only clock a message has, the lanes hold up the chat whose voice note is
// being read and no other, and the intake owns every rule that turns a message into attachments.
//
// The shared bot is polled from the start. The households' own bots are their configuration's, read
// across households at once (IHouseholdConfiguration.TelegramBotsAsync, which takes no proof: nothing
// has named a household yet) and again every BotSettings.Refresh, so a bot saved, changed or removed
// starts or stops within moments of the save being announced, and an accounts service that cannot
// answer leaves the bots already polling as they are.
public sealed class TelegramBotService : BackgroundService
{
    private const int PollTimeoutSeconds = 30;

    private readonly BotRegistry _botRegistry;
    private readonly ChannelNotificationEmitter _notificationEmitter;
    private readonly ApprovalCallbackRouter _approvalCallbackRouter;
    private readonly QuestionRouter _questions;
    private readonly VoiceNoteDictation _dictation;
    private readonly TelegramGate _gate;
    private readonly ChatAgents _chatAgents;
    private readonly ChatApprovals _chatApprovals;
    private readonly IHouseholdConfiguration _households;
    private readonly BotSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<TelegramBotService> _logger;
    private readonly AlbumBuffer _albums;
    private readonly ChatLanes _lanes;
    private readonly Dictionary<string, Poller> _pollers = [];

    // Well inside what a host waits for its services to stop.
    private static readonly TimeSpan _letGoWithin = TimeSpan.FromSeconds(3);

    public TelegramBotService(
        BotRegistry botRegistry,
        ChannelNotificationEmitter notificationEmitter,
        ApprovalCallbackRouter approvalCallbackRouter,
        QuestionRouter questions,
        VoiceNoteDictation dictation,
        TelegramGate gate,
        ChatAgents chatAgents,
        ChatApprovals chatApprovals,
        IHouseholdConfiguration households,
        BotSettings settings,
        TimeProvider timeProvider,
        ILogger<TelegramBotService> logger)
    {
        _botRegistry = botRegistry;
        _notificationEmitter = notificationEmitter;
        _approvalCallbackRouter = approvalCallbackRouter;
        _questions = questions;
        _dictation = dictation;
        _gate = gate;
        _chatAgents = chatAgents;
        _chatApprovals = chatApprovals;
        _households = households;
        _settings = settings;
        _time = timeProvider;
        _logger = logger;
        _lanes = new ChatLanes(logger);
        _albums = new AlbumBuffer(timeProvider, ReleaseAlbumAsync);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Telegram bot polling started");

        try
        {
            using var refresh = new PeriodicTimer(_settings.Refresh, _time);
            do
            {
                await RefreshAsync(stoppingToken);
            } while (await refresh.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await Task.WhenAll(_pollers.Values.Select(poller => poller.Polling));
        _pollers.Values.ToList().ForEach(poller => poller.Stop.Dispose());
        _logger.LogInformation("Telegram bot polling stopped");
    }

    private async Task RefreshAsync(CancellationToken stoppingToken)
    {
        try
        {
            _botRegistry.Replace(await _households.TelegramBotsAsync(stoppingToken));
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read the households' Telegram bots; the bots already polling go on");
        }

        var current = _botRegistry.All;
        foreach (var gone in _pollers.Values.Where(poller => !current.Contains(poller.Bot)).ToList())
        {
            await gone.Stop.CancelAsync();
            await gone.Polling;
            gone.Stop.Dispose();
            _pollers.Remove(gone.Bot.Key);
        }

        foreach (var bot in current.Where(bot => !_pollers.ContainsKey(bot.Key)))
        {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _pollers[bot.Key] = new Poller(bot, stop, Task.Run(() => PollBotAsync(bot, stop.Token), CancellationToken.None));
        }
    }

    private async Task PollBotAsync(TelegramBot bot, CancellationToken stoppingToken)
    {
        // Past the last update handled, and what Telegram was last asked for: asking is what lets go of the ones before.
        int? offset = null;
        int? asked = null;
        using var lanesGiveUp = new CancellationTokenSource();
        // Taken here: a lane can outlast the poller, and what is left in it reads this after the source is gone.
        var giveUp = lanesGiveUp.Token;

        _logger.LogInformation("Started polling the bot {Bot}", bot.Key);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                asked = offset;
                var updates = await bot.Client.GetUpdates(
                    offset: offset,
                    timeout: PollTimeoutSeconds,
                    cancellationToken: stoppingToken);

                foreach (var update in updates)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    if (WaitsForAVoiceNote(bot, update) is { } message)
                    {
                        _lanes.Add(bot.Key, message.Chat.Id, () => HandleInItsLaneAsync(bot, update, message, giveUp));
                    }
                    else
                    {
                        await ProcessOrLogAsync(bot, update, stoppingToken);
                    }

                    offset = update.Id + 1;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Telegram polling error for the bot {Bot}: {Message}", bot.Key, ex.Message);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        await Task.WhenAll(
            offset != asked ? LetGoOfHandledAsync(bot, offset) : Task.CompletedTask,
            FinishLanesAsync(bot, lanesGiveUp));

        _logger.LogInformation("Stopped polling the bot {Bot}", bot.Key);
    }

    // Stopped partway through a batch, which Telegram would hand out again whole: the messages handled already
    // would run a second time.
    private async Task LetGoOfHandledAsync(TelegramBot bot, int? offset)
    {
        using var within = new CancellationTokenSource(_letGoWithin, _time);
        try
        {
            await bot.Client.GetUpdates(offset: offset, limit: 1, timeout: 0, cancellationToken: within.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The bot {Bot} could not say which updates it had handled; Telegram will send them again", bot.Key);
        }
    }

    // A message its chat's order keeps behind a voice note, the note itself included. An album has its own wait first
    // (ReleaseAlbumAsync).
    private Message? WaitsForAVoiceNote(TelegramBot bot, Update update) =>
        update.Message is { MediaGroupId: null } message
        && (message.Voice is not null || _lanes.IsBusy(bot.Key, message.Chat.Id))
            ? message
            : null;

    // Telegram lets go of a message in a lane with the poll after it, so one the stop cuts short is lost there, and
    // its sender is asked for it again.
    private async Task HandleInItsLaneAsync(TelegramBot bot, Update update, Message message, CancellationToken giveUp)
    {
        try
        {
            giveUp.ThrowIfCancellationRequested();
            await ProcessOrLogAsync(bot, update, giveUp);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The bot {Bot} stopped before it had handled update {UpdateId}", bot.Key, update.Id);
            if (IsBotMessage(message.Text ?? message.Caption ?? string.Empty, [message]))
            {
                await AskForItAgainAsync(bot, message);
            }
        }
    }

    private async Task AskForItAgainAsync(TelegramBot bot, Message message)
    {
        using var within = new CancellationTokenSource(_letGoWithin, _time);
        try
        {
            await bot.Client.SendMessage(
                message.Chat.Id, "I was stopped before I got to this message: please send it again.",
                replyParameters: message.Id, cancellationToken: within.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not ask chat {ChatId} for a message again", message.Chat.Id);
        }
    }

    // A moment for what is being read, then a moment to say it was not.
    private async Task FinishLanesAsync(TelegramBot bot, CancellationTokenSource giveUp)
    {
        var lanes = _lanes.AllOf(bot.Key);
        await Task.WhenAny(lanes, Task.Delay(_letGoWithin, _time));
        await giveUp.CancelAsync();
        await Task.WhenAny(lanes, Task.Delay(_letGoWithin, _time));
    }

    // A failure is its own update's alone: the next poll lets go of the whole batch, whose other updates are
    // other people's.
    private async Task ProcessOrLogAsync(TelegramBot bot, Update update, CancellationToken stoppingToken)
    {
        try
        {
            await ProcessUpdateAsync(bot, update, stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "The bot {Bot} could not handle update {UpdateId}", bot.Key, update.Id);
        }
    }

    private async Task ProcessUpdateAsync(TelegramBot bot, Update update, CancellationToken cancellationToken)
    {
        if (update.CallbackQuery is not null)
        {
            // A question's button or an approval's: each router knows its own keyboards' data.
            if (!await _questions.HandleCallbackQueryAsync(bot.Client, update.CallbackQuery, cancellationToken))
            {
                await _approvalCallbackRouter.HandleCallbackQueryAsync(bot.Client, update.CallbackQuery, cancellationToken);
            }

            return;
        }

        if (update.Message is not { } message)
        {
            return;
        }

        // An album arrives as one update per file. It is held until the group goes quiet, so the
        // turn carries every reference and the caption, wherever in the group it landed.
        if (message.MediaGroupId is not null)
        {
            _albums.Add(bot, message);
            return;
        }

        await HandleMessagesAsync(bot, [message], cancellationToken);
    }

    // The buffer cannot tell a sender to try again, so a released group must never throw back at
    // it. It also runs uncancelled: the group was already acknowledged to Telegram, and dropping
    // it because the pump has stopped would lose files nobody can resend.
    private async Task ReleaseAlbumAsync(Album album)
    {
        // Sent after a voice note still being read, it is handled after it.
        var chatId = album.Messages[0].Chat.Id;
        if (_lanes.IsBusy(album.Bot.Key, chatId))
        {
            _lanes.Add(album.Bot.Key, chatId, () => HandleAlbumAsync(album));
            return;
        }

        await HandleAlbumAsync(album);
    }

    private async Task HandleAlbumAsync(Album album)
    {
        try
        {
            await HandleMessagesAsync(album.Bot, album.Messages, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to handle a released Telegram album for the bot {Bot}", album.Bot.Key);
        }
    }

    private async Task HandleMessagesAsync(
        TelegramBot bot,
        IReadOnlyList<Message> messages,
        CancellationToken cancellationToken)
    {
        var botClient = bot.Client;
        var first = messages[0];
        var content = messages
            .Select(m => m.Text ?? m.Caption)
            .FirstOrDefault(text => !string.IsNullOrEmpty(text)) ?? string.Empty;

        // A plain message in a group is said to nobody here, with one exception: its sender's reply
        // to a question the model put to them, which answers it and is never a turn (below).
        var addressed = IsBotMessage(content, messages);
        if (!addressed && !await _questions.IsAnswerByReplyAsync(botClient, first, cancellationToken))
        {
            return;
        }

        var chatId = first.Chat.Id;
        var conversationId = ConversationIdentity.ForChat(chatId, first.MessageThreadId).ConversationId;
        var intake = AttachmentIntake.Read(bot.Key, conversationId, messages);

        // A voice note is the one piece of media that becomes words rather than a file, so it is
        // read here and not by the intake, which mints references.
        var voice = messages.Select(m => m.Voice).OfType<Voice>().FirstOrDefault();

        // A message with neither words nor files is not a turn: a service message in a forum
        // thread qualifies under the addressing rule and must still cost nothing.
        if (content.Length == 0 && voice is null && intake.Attachments.Count == 0 && intake.Refusals.Count == 0)
        {
            return;
        }

        // Admitted by the account the sender's numeric id is linked to, never by a username, which
        // is its owner's to change and Telegram's to reassign, or a chat's name or a first name,
        // which are anybody's to pick. Anything else the gate has answered already.
        if (await _gate.AdmitAsync(bot, first, content, cancellationToken) is not { } person)
        {
            return;
        }

        // Who answers here and whether they ask, asked by somebody let in: a stranger is only ever shown the ways in.
        var said = TelegramCommand.Of(content) switch
        {
            (ChatAgents.Command, var argument) => await _chatAgents.AnswerAsync(bot, chatId, person, argument, cancellationToken),
            (ChatApprovals.Command, var argument) =>
                await _chatApprovals.AnswerAsync(conversationId, person.Account, argument, cancellationToken),
            _ => null
        };
        if (said is not null)
        {
            await botClient.SendMessage(
                chatId, said, replyParameters: first.MessageId, cancellationToken: cancellationToken);
            return;
        }

        // The turn's sender stays the username, the name the agent shows the model; a person with
        // no username has nothing else to go by, so their id stands in. Who the turn is, approvals
        // included, is the account the assertion names.
        var from = first.From!;
        var sender = from.Username ?? $"{from.Id}";

        // A household's bot is its agent's. On the shared bot the chat's pick answers, and a chat that
        // picked none names no agent, which the agent answers with the household's default.
        var agentId = bot.AgentId ?? await _chatAgents.ChosenAsync(person.Account.TenantId, chatId, cancellationToken);

        // A group reply let in only as a question's answer is no message to the bot otherwise: one that
        // carries a file answers nothing (below), so it ends here as the plain group message it is,
        // before anything is said about its file or the chat is made this bot's to write through.
        if (!addressed && (intake.Attachments.Count > 0 || intake.Refusals.Count > 0))
        {
            return;
        }

        if (addressed)
        {
            _botRegistry.RegisterChat(chatId, bot);
        }

        await ReportRefusalsAsync(botClient, first, intake, cancellationToken);

        // Nothing survived, so the reply is the whole response.
        if (content.Length == 0 && voice is null && intake.Attachments.Count == 0)
        {
            return;
        }

        // Transcribed after the authorisation check, so a stranger's voice note costs no download
        // and no transcription. A caption is words the person said too, so both reach the agent:
        // the caption, a newline, then the transcript.
        if (voice is not null)
        {
            switch (await _dictation.ReadAsync(botClient, voice, person.Account.TenantId, cancellationToken))
            {
                // No turn, even with a caption: an answer to half of what someone said is worse
                // than saying the other half could not be made out.
                case Dictation.Refused refused:
                    await botClient.SendMessage(
                        first.Chat.Id, refused.Reply, replyParameters: first.MessageId,
                        cancellationToken: cancellationToken);
                    return;

                case Dictation.Words words:
                    content = string.Join(
                        "\n", new List<string> { content, words.Transcript }.Where(part => part.Length > 0));
                    break;
            }
        }

        // Words from the person a question waits on, typed or dictated, are its answer and no turn:
        // one would queue behind the turn that waits for them. A message carrying a file is not
        // taken, since answering by its caption would lose the file. A group reply that was let in
        // only as an answer, to a question that ended meanwhile, is the plain message it always was.
        var taking = intake.Attachments.Count == 0
            ? await _questions.TryAnswerAsync(botClient, first, content, cancellationToken)
            : QuestionTaking.NotAnAnswer;
        if (taking.Told is { } told)
        {
            await botClient.SendMessage(chatId, told, replyParameters: first.MessageId, cancellationToken: cancellationToken);
        }

        if (taking.Taken || taking.Told is not null || !addressed)
        {
            return;
        }

        // Unlike Schedule/Library (a durable record
        // that simply stays due), Telegram has no channel-level way to signal "try again later" back
        // to the sender — so nothing here gates on liveness. The buffer-always policy targets the
        // well-known "channel-telegram" subscriber id and creates its queue on demand, so buffering
        // holds unconditionally: through a disconnect (PruneIdle only evicts an empty, hour-idle
        // subscriber), and even before the agent's first poll after a server restart or an idle
        // eviction. A late reconnect still delivers, bounded only by the inbox capacity. The emit's
        // return value is read for the warning alone.
        var live = await _notificationEmitter.EmitAsync(
            new ChannelMessageNotification
            {
                ConversationId = conversationId,
                Sender = sender,
                Content = content,
                AgentId = agentId,
                // The turn acts for the account; its user id stays the sender, the name the approval
                // router still knows the person by.
                Principal = new Principal(ChannelIds.Telegram, sender, person.Account),
                // What the agent believes about who this is: the accounts service's word from the
                // answer that admitted the sender (TelegramAccess keeps it no longer than LinkCache).
                Assertion = person.Assertion,
                Attachments = intake.Attachments.Count > 0 ? intake.Attachments : null,
                ReviewCopy = ReviewOf(first.Chat, person),
                Timestamp = DateTimeOffset.UtcNow
            },
            cancellationToken);

        if (!live)
        {
            _logger.LogWarning(
                "No live channel_receive subscriber; buffering message from {Sender} for later delivery", sender);
        }

        _logger.LogDebug("Emitted message notification for conversation {ConversationId} from {Sender} (bot: {Bot}, agent: {AgentId})",
            conversationId, sender, bot.Key, agentId);
    }

    // Every turn asks, so a person's Telegram conversations sit among their topics in the chat
    // client. The bot names the chat and says whether it is a group's; whose the copy is, and where
    // it goes, is the review host's to decide (ADR 0046).
    private static ReviewCopy ReviewOf(Chat chat, ResolvedAccount person) =>
        chat.Type == ChatType.Private
            ? new ReviewCopy { Title = $"Telegram: {person.DisplayName}" }
            : new ReviewCopy { Title = $"Telegram: {chat.Title ?? "group"}", Group = true };

    // Every refusal for one message in a single reply quoting the item that failed and naming its
    // file, the way the gate answers a stranger. A refusal is a property of one file and drops only
    // that file; no file is refused over the model, which is told of what it cannot read instead.
    // A reply that cannot be sent costs no turn: what is left of the message is still said.
    private async Task ReportRefusalsAsync(
        ITelegramBotClient botClient, Message first, Intake intake, CancellationToken cancellationToken)
    {
        if (intake.Refusals.Count == 0)
        {
            return;
        }

        try
        {
            await botClient.SendMessage(
                first.Chat.Id,
                string.Join("\n", intake.Refusals.Select(refusal => refusal.Reason)),
                replyParameters: intake.Refusals[0].MessageId,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not tell chat {ChatId} which of its files were refused", first.Chat.Id);
        }
    }

    // Everything in a private chat is said to the bot, so it all qualifies — a stranger's plain "hola"
    // included, who is then shown the ways in rather than silence (user's decision, 2026-11-06). In a
    // group only a command prefix or a forum thread addresses the bot, with the caption standing in
    // for the text, so a media message qualifies under exactly the same rule and one with an empty
    // caption is a legitimate turn.
    private static bool IsBotMessage(string content, IReadOnlyList<Message> messages) =>
        messages[0].Chat.Type == ChatType.Private
        || content.StartsWith('/')
        || messages.Any(m => m.MessageThreadId.HasValue);

    public override void Dispose()
    {
        _albums.Dispose();
        base.Dispose();
    }

    private sealed record Poller(TelegramBot Bot, CancellationTokenSource Stop, Task Polling);
}