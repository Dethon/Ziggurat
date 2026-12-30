using Microsoft.AspNetCore.Components;

namespace Tests.Unit.WebChat.Client.Components;

// A page rendered for its markup alone goes nowhere.
internal sealed class StillNavigation : NavigationManager
{
    public StillNavigation() => Initialize("https://chat.test/", "https://chat.test/admin/settings");

    protected override void SetNavigationLockState(bool value)
    {
    }
}