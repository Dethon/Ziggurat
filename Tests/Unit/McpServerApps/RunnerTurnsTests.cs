using McpServerApps.Background;
using Shouldly;

namespace Tests.Unit.McpServerApps;

public class RunnerTurnsTests
{
    private readonly RunnerTurns _turns = new();

    [Fact]
    public async Task AChecksTurn_GoesAheadOfTheTimersWaiting_AndNeverTakesOneThatIsHeld()
    {
        var order = new List<string>();
        var held = await _turns.ForTheTimerAsync(CancellationToken.None);
        async Task take(string name, Task<IDisposable> turn)
        {
            using (await turn)
            {
                order.Add(name);
            }
        }

        Task[] waiting =
        [
            take("timer 1", _turns.ForTheTimerAsync(CancellationToken.None)), take("timer 2", _turns.ForTheTimerAsync(CancellationToken.None)),
            take("check 1", _turns.ForACheckAsync(CancellationToken.None)), take("check 2", _turns.ForACheckAsync(CancellationToken.None))
        ];
        _turns.Waiting.ShouldBe(4);
        order.ShouldBeEmpty();

        held.Dispose();
        await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(10));

        order.ShouldBe(["check 1", "check 2", "timer 1", "timer 2"]);
    }

    [Fact]
    public async Task OneThatGivesUp_IsPassedOver_AndATurnIsPassedOnOnce()
    {
        using var giveUp = new CancellationTokenSource();
        var held = await _turns.ForACheckAsync(CancellationToken.None);
        var left = _turns.ForACheckAsync(giveUp.Token);
        var next = _turns.ForTheTimerAsync(CancellationToken.None);
        var last = _turns.ForTheTimerAsync(CancellationToken.None);

        await giveUp.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(left);
        held.Dispose();
        held.Dispose();

        var turn = await next.WaitAsync(TimeSpan.FromSeconds(10));
        await Eventually.Settle();
        last.IsCompleted.ShouldBeFalse();
        turn.Dispose();
        (await last.WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
        (await _turns.ForTheTimerAsync(CancellationToken.None)).Dispose();
    }

    // Given up as it comes, whichever is first, a turn is never lost: the next can always have it.
    [Fact]
    public async Task ATurnGivenUpAsItComes_IsNeverLost()
    {
        for (var i = 0; i < 2000; i++)
        {
            using var giveUp = new CancellationTokenSource();
            var held = await _turns.ForTheTimerAsync(CancellationToken.None);
            var waiting = _turns.ForACheckAsync(giveUp.Token);
            await Task.WhenAll(Task.Run(held.Dispose), Task.Run(giveUp.Cancel));
            try
            {
                (await waiting).Dispose();
            }
            catch (OperationCanceledException)
            {
            }

            (await _turns.ForTheTimerAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
        }
    }
}