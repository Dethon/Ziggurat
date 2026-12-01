using Domain.DTOs.Channel;
using McpServerApps.Notifications;
using McpServerApps.Store;

namespace McpServerApps.ViewerSettings;

// A person found to have lost an app (AppStanding.AccessOver): what it keeps of them goes. That is more than
// turning its notifications off, which keeps what they picked.
public sealed class AccessEndings(NotificationChoices choices, ViewerSettingsStore settings)
{
    // Their choice last: it is why they are judged, so one cut short between the two is found again.
    public async Task EndAsync(BuiltApp app, Account person, CancellationToken ct)
    {
        await settings.ForgetAsync(app, person, ct);
        await choices.TurnOffAsync(app, person, ct);
    }
}