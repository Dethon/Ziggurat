using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Exceptions;
using Mcp.Hosting;
using McpServerSugary.Store;
using Microsoft.Extensions.Logging;

namespace McpServerSugary.Glucose;

// The zone a person's glucose watches are judged in: their household's, proved by the delegation the agent
// signed for a watch's last write, since a poll has no call to prove it with. An alarm never waits on it or goes
// silent for it: while the accounts service cannot be asked it is the last one it named, and where nothing
// proves the household it is the one their phones saved (HomeCalendar.OnSaved).
public sealed class WatchedHouseholdClocks(
    IHouseholdConfiguration households, HomeCalendar calendar, TimeProvider clock, ILogger<WatchedHouseholdClocks> logger)
{
    // A service that hangs is not asked again at every poll, each waiting out its timeout.
    private static readonly TimeSpan _afterFailure = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, TimeZoneInfo> _lastNamed = new(StringComparer.Ordinal);
    private long _askAgainAtTicks = DateTimeOffset.MinValue.UtcTicks;

    public async Task<TimeZoneInfo> ZoneOfAsync(
        Account person, IEnumerable<string> delegations, IEnumerable<string?> savedByPhones, CancellationToken ct)
    {
        if (clock.GetUtcNow().UtcTicks >= Volatile.Read(ref _askAgainAtTicks))
        {
            foreach (var delegation in delegations)
            {
                try
                {
                    return _lastNamed[person.TenantId] =
                        await CallHousehold.OfFire(person.TenantId, delegation, households).ZoneAsync(calendar.Zone, ct);
                }
                // Its key was retired: another watch of theirs may hold one that still proves them.
                catch (HouseholdConfigRefusedException)
                {
                }
                catch (AccountsUnavailableException ex)
                {
                    Volatile.Write(ref _askAgainAtTicks, (clock.GetUtcNow() + _afterFailure).UtcTicks);
                    logger.LogWarning(ex,
                        "Could not ask household {HouseholdId}'s zone; its glucose watches are judged on the last one known", person.TenantId);
                    break;
                }
            }
        }

        return _lastNamed.GetValueOrDefault(person.TenantId) ?? calendar.OnSaved(savedByPhones).Zone;
    }
}