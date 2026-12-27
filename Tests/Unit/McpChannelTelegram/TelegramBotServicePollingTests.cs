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
            .Returns((AnswerCallbackQueryRequest _, CancellationToken ct) =>
            {
                _harness.Stop();
                return Task.FromException<bool>(new OperationCanceledException(ct));
            });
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
            .Returns((AnswerCallbackQueryRequest _, CancellationToken ct) =>
            {
                _harness.Stop();
                return Task.FromException<bool>(new OperationCanceledException(ct));
            });
        await _harness.ReceiveAsync();
        _harness.Enqueue(new Update { Id = 1, Message = TelegramPollingHarness.TextMessage("hola") }, Tap(2));

        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).Select(i => i.Message!.Content).ShouldBe(["hola"]);
        _harness.Offsets.ShouldBe([null, 2]);
        _harness.Logs.Messages.ShouldBeEmpty();
    }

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