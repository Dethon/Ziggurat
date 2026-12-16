using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State.Admin;

namespace WebChat.Client.State.Effects;

// The admin area's apps page asks the admin API through here: each of the household's apps' own storage limit
// loaded when the page opens, and saved whole when the owner saves them.
public sealed class HouseholdAppStorageEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly IAdminService _admin;
    private readonly IAccountService _accounts;
    private readonly IDisposable _loadRegistration;
    private readonly IDisposable _saveRegistration;

    public HouseholdAppStorageEffect(
        Dispatcher dispatcher, IAdminService admin, IAccountService accounts, ILogger<HouseholdAppStorageEffect> logger)
    {
        _dispatcher = dispatcher;
        _admin = admin;
        _accounts = accounts;

        _loadRegistration = dispatcher.RegisterHandler<LoadHouseholdAppStorage>(
            _ => LoadAsync().LogFaults(logger, nameof(LoadHouseholdAppStorage)));
        _saveRegistration = dispatcher.RegisterHandler<SaveHouseholdAppStorage>(
            action => SaveAsync(action.Limits, action.Loaded).LogFaults(logger, nameof(SaveHouseholdAppStorage)));
    }

    public async Task LoadAsync() =>
        Settle(await _admin.GetAppStorageAsync(), answered => new HouseholdAppStorageLoaded(answered.Value));

    public async Task SaveAsync(AppStorageSection limits, AppStorageSection? loaded = null) =>
        Settle(await _admin.SaveAppStorageAsync(limits, loaded),
            answered => new HouseholdAppStorageSaved(answered.Value, answered.Warning));

    private void Settle(AdminAnswer<AdminAppStorage> answer, Func<AdminAnswer<AdminAppStorage>.Answered, IAction> outcome) =>
        _dispatcher.Settle(_accounts, answer, outcome, notice => new HouseholdAppStorageNotSaved(notice));

    public void Dispose()
    {
        _loadRegistration.Dispose();
        _saveRegistration.Dispose();
    }
}