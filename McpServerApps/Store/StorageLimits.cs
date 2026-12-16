using Domain.Contracts;
using McpServerApps.Settings;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Store;

// The bytes an app's repository may hold: the one place it is decided. The household's app storage section is
// its owners' word for an app of its own, read on the call's proof; what it leaves unset is the deployment's
// (Quotas:BytesPerRepository). Unlike an ask's cap, what cannot be read meets the deployment's (user's
// decision, 2026-12-16): editing goes on through an outage, and an app an owner let grow past it waits for
// the section again.
public sealed class StorageLimits(AppsSettings settings, ILogger<StorageLimits> logger)
{
    public async Task<long> BytesOfAsync(BuiltApp app, ICallHousehold? household, CancellationToken ct)
    {
        if (household is null)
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
            return settings.Quotas.BytesPerRepository;
        }
    }
}