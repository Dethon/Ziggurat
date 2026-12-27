using System.Runtime.CompilerServices;

namespace Domain.Alerts;

// When a person is told on their phone of an alert ringing for them. A notification sounds once and an alarm rings
// until it is stopped, so one goes out as it begins and again every two minutes; a timer is over by its second.
public static class AlertReminders
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(2);

    // Yields at each one, with how long it is worth hearing: until the next, or the end of the ring.
    public static async IAsyncEnumerable<TimeSpan> While(
        TimeSpan ringsFor, TimeProvider time, [EnumeratorCancellation] CancellationToken ringing)
    {
        using var next = new PeriodicTimer(Every, time);
        for (var left = ringsFor; left > TimeSpan.Zero; left -= Every)
        {
            yield return left < Every ? left : Every;
            if (left <= Every)
            {
                yield break;
            }

            await next.WaitForNextTickAsync(ringing);
        }
    }
}