using Domain.Alerts;
using Shouldly;

namespace Tests.Unit.Domain.Alerts;

public class AlertRemindersTests
{
    private readonly ArmedClock _clock = new();

    // Held no longer than it is news: a phone out of reach through one of them is told by the next alone.
    [Theory]
    [InlineData(120, new[] { 120 })]
    [InlineData(300, new[] { 120, 120, 60 })]
    [InlineData(60, new[] { 60 })]
    public async Task AnAlert_IsToldOfAsItBegins_AndEveryTwoMinutesItRingsOn(int ringsFor, int[] heldFor)
    {
        var told = new List<TimeSpan>();
        var telling = Task.Run(async () =>
        {
            await foreach (var held in AlertReminders.While(TimeSpan.FromSeconds(ringsFor), _clock, CancellationToken.None))
            {
                lock (told)
                {
                    told.Add(held);
                }
            }
        });

        await _clock.WaitUntilArmedAsync(AlertReminders.Every);
        await Eventually.Until(() =>
        {
            if (telling.IsCompleted)
            {
                return true;
            }

            _clock.Advance(AlertReminders.Every);
            return false;
        }, "the ring to be over");

        told.ShouldBe([.. heldFor.Select(seconds => TimeSpan.FromSeconds(seconds))]);
    }
}