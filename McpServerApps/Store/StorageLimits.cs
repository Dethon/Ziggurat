using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Household;
using McpServerApps.Settings;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Store;

// The bytes an app's repository may hold: the one place it is decided. The household's app storage section is
// its owners' word for an app of its own, read on the call's proof; what it leaves unset is the deployment's
// (Quotas:BytesPerRepository). Unlike an ask's cap, what cannot be read meets the deployment's (user's
// decision, 2026-12-16): editing goes on through an outage, and an app an owner let grow past it waits for
// the section again.
public sealed class StorageLimits(AppsSettings settings, TimeProvider clock, ILogger<StorageLimits> logger)
{
    // How long a household whose section could not be read goes without being asked for it again. A file copied
    // in is a call for each of its parts, and an accounts service slow to fail would cost each its timeout.
    private static readonly TimeSpan _unasked = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _askAgainAt = new(StringComparer.Ordinal);

    public async Task<long> BytesOfAsync(BuiltApp app, ICallHousehold? household, CancellationToken ct)
    {
        if (household is null || _askAgainAt.GetValueOrDefault(app.HouseholdId) > clock.GetUtcNow())
        {
            return settings.Quotas.BytesPerRepository;
        }

        try
        {
            return (await household.AppStorageAsync(ct)).BytesOf(app.Id, settings.Quotas.BytesPerRepository);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read household {Household}'s app storage for app {App}; the deployment's limit stands",
                app.HouseholdId, app.Id);
            // A refusal is at once, and of the one call's proof.
            if (ex is not HouseholdConfigRefusedException)
            {
                _askAgainAt[app.HouseholdId] = clock.GetUtcNow() + _unasked;
            }

            return settings.Quotas.BytesPerRepository;
        }
    }
}