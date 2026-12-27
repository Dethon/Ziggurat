using System.Collections.Concurrent;
using Moq;
using Shouldly;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;

namespace Tests.Unit.McpChannelTelegram;

// Telegram hands a poller everything that waited in one batch, several people's at once, and lets go of all of
// it on the next poll: what the batch's handling skips, nobody hears of again.
public class TelegramBotServicePollingTests : IDisposable
{
    private readonly TelegramPollingHarness _harness = new();

    [Fact]
    public async Task AnUpdateThatCannotBeHandled_CostsOnlyItself_AndIsNamedInTheLog()
    {
        _harness.BotClient
            .Setup(b => b.SendRequest(It.IsAny<AnswerCallbackQueryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiRequestException("Bad Request: query is too old and response timeout expired", 400));
        await _harness.ReceiveAsync();
        _harness.Enqueue(
            Tap(1),
            new Update { Id = 2, Message = TelegramPollingHarness.TextMessage("hola") },
            Tap(3),
            new Update { Id = 4, Message = TelegramPollingHarness.TextMessage("adiós", chatId: 200, username: "bob", userId: TelegramPollingHarness.BobId) });

        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).Select(i => i.Message!.Content).ShouldBe(["hola", "adiós"]);
        var errors = _harness.Logs.Messages.ToList();
        errors.Count.ShouldBe(2);
        errors[0].ShouldContain(_harness.Bot.Key);
        errors[0].ShouldContain("update 1");
        errors[1].ShouldContain("update 3");
        // Asked for what comes after the batch, once: nothing handled is handed out again.
        _harness.Offsets.ShouldBe([null, 5]);
    }

    [Fact]
    public async Task AStopWhileABatchIsHandled_HandlesNoMoreOfIt()
    {
        _harness.BotClient
            .Setup(b => b.SendRequest(It.IsAny<AnswerCallbackQueryRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AnswerCallbackQueryRequest _, CancellationToken ct) => _harness.StoppedDuringAsync<bool>(ct));
        await _harness.ReceiveAsync();
        _harness.Enqueue(Tap(1), new Update { Id = 2, Message = TelegramPollingHarness.TextMessage("hola") });

        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldBeEmpty();
        _harness.Logs.Messages.ShouldBeEmpty();
        _harness.Offsets.ShouldBe([null]);
    }

    // Telegram gives a batch again until it is asked for what comes after it, so one stopped partway ran its first
    // messages a second time once the server was back.
    [Fact]
    public async Task AStopPartwayThroughABatch_LetsGoOfWhatWasHandled_AndOfNothingElse()
    {
        _harness.BotClient
            .Setup(b => b.SendRequest(It.IsAny<AnswerCallbackQueryRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AnswerCallbackQueryRequest _, CancellationToken ct) => _harness.StoppedDuringAsync<bool>(ct));
        await _harness.ReceiveAsync();
        _harness.Enqueue(new Update { Id = 1, Message = TelegramPollingHarness.TextMessage("hola") }, Tap(2));

        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).Select(i => i.Message!.Content).ShouldBe(["hola"]);
        _harness.Offsets.ShouldBe([null, 2]);
        _harness.Logs.Messages.ShouldBeEmpty();
    }

    // Whisper takes seconds over a note, minutes when it is busy, and everybody else on the bot waited behind it.
    [Fact]
    public async Task AVoiceNoteBeingRead_HoldsUpItsOwnChatAlone_WhichKeepsItsOrder()
    {
        var read = new TaskCompletionSource();
        _harness.Transcriber.Answers = read.Task;
        _harness.Transcriber.Result = new() { Text = "compra pan" };
        await _harness.ReceiveAsync();
        _harness.OnBatch(2, read.SetResult);
        _harness.EnqueueSequence(
            (TimeSpan.Zero, [VoiceNote(1), FromBob(2, "hola")]),
            (TimeSpan.Zero, [new Update { Id = 3, Message = TelegramPollingHarness.TextMessage("y leche") }, FromBob(4, "¿estás?")]),
            (TimeSpan.Zero, []));

        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).Select(i => i.Message!.Content).ShouldBe(["hola", "¿estás?", "compra pan", "y leche"]);
    }

    // The note was let go of at Telegram, so nobody hands it out again: its sender is told to.
    [Fact]
    public async Task AStopWhileAVoiceNoteIsRead_WaitsForItAMoment_ThenTellsItsSenderToSendItAgain()
    {
        _harness.Transcriber.Answers = new TaskCompletionSource().Task;
        await _harness.ReceiveAsync();
        _harness.Enqueue(VoiceNote(1));

        var run = _harness.RunAsync();
        await _harness.Time.AdvancePastAsync(TimeSpan.FromSeconds(3));
        await run;

        _harness.Sent.ShouldHaveSingleItem().Text.ShouldContain("send it again");
        (await _harness.ReceiveAsync()).ShouldBeEmpty();
    }

    // Its chat's next message found the lane's own wait already gone, which ended the lane with everything behind it.
    [Fact]
    public async Task AMessageBehindAVoiceNoteTheStopOutlasted_IsAskedForAgainToo()
    {
        var asked = new ConcurrentQueue<int>();
        var saying = new TaskCompletionSource<Message>();
        _harness.BotClient
            .Setup(b => b.SendRequest(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Returns((SendMessageRequest request, CancellationToken _) =>
            {
                asked.Enqueue(request.ReplyParameters!.MessageId!.Value);
                return saying.Task;
            });
        _harness.Transcriber.Answers = new TaskCompletionSource().Task;
        await _harness.ReceiveAsync();
        var behind = TelegramPollingHarness.TextMessage("y leche");
        behind.Id = 11;
        _harness.Enqueue(VoiceNote(1), new Update { Id = 2, Message = behind });

        var run = _harness.RunAsync();
        await _harness.Time.AdvancePastAsync(TimeSpan.FromSeconds(3));
        // The poller's second wait, armed beside the first message's own.
        await _harness.Time.AdvancePastAsync(TimeSpan.FromSeconds(3), previously: 2);
        await run;
        saying.SetResult(new Message());

        await Eventually.Until(() => asked.Count == 2, "both are asked for again");
        asked.ShouldBe([10, 11]);
    }

    private Update VoiceNote(int id)
    {
        _harness.GivenTelegramHolds("voice-1", TelegramPollingHarness.OggOpusFixture, "voice/file_1.oga");
        var message = TelegramPollingHarness.MediaMessage();
        message.Voice = TelegramPollingHarness.VoiceNote();
        return new Update { Id = id, Message = message };
    }

    private static Update FromBob(int id, string words) => new()
    {
        Id = id,
        Message = TelegramPollingHarness.TextMessage(words, chatId: 200, username: "bob", userId: TelegramPollingHarness.BobId)
    };

    public void Dispose() => _harness.Dispose();

    // On an approval that ran out, whose keyboard a restart left on screen.
    private static Update Tap(int id) => new()
    {
        Id = id,
        CallbackQuery = new CallbackQuery
        {
            Id = $"cb-{id}",
            Data = $"tool_approve:{Guid.NewGuid():N}",
            From = new User { Id = TelegramPollingHarness.AliceId, IsBot = false, FirstName = "Alice" }
        }
    };
}