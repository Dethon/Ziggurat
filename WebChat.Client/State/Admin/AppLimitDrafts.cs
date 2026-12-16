using Domain.DTOs.Admin;
using Domain.DTOs.Household;

namespace WebChat.Client.State.Admin;

// The apps page's caps on asks between loading and saving: the household's default, and each app's own
// (AppLimitDrafts). None is no cap of the app's own.
public sealed class AppCapDrafts
{
    private AppCapDrafts(int? household, IReadOnlyList<AppLimitDraft> apps)
    {
        Household = household;
        Apps = apps;
    }

    public int? Household { get; set; }

    public IReadOnlyList<AppLimitDraft> Apps { get; }

    public static AppCapDrafts Of(AdminAppAsks loaded) =>
        new(loaded.Caps.DailyCap, AppLimitDrafts.Of(loaded.Caps.Apps, loaded.Apps));

    // Only the caps set: an app with none meets the household's.
    public AppAsksSection ToSection() => new() { DailyCap = Household, Apps = AppLimitDrafts.Set(Apps) };
}

// The apps page's storage limits between loading and saving: each app's own (AppLimitDrafts), in MiB. None is
// no limit of the app's own.
public sealed class AppStorageDrafts
{
    private AppStorageDrafts(IReadOnlyList<AppLimitDraft> apps) => Apps = apps;

    public IReadOnlyList<AppLimitDraft> Apps { get; }

    public static AppStorageDrafts Of(AdminAppStorage loaded) => new(AppLimitDrafts.Of(loaded.Limits.Apps, loaded.Apps));

    // Only the limits set: an app with none meets the deployment's.
    public AppStorageSection ToSection() => new() { Apps = AppLimitDrafts.Set(Apps) };
}

// Each of the household's published apps in the order listed, with its own limit if it has one, then each limit
// kept for an app no longer listed (deleted since, or the apps server not answering), by its id, so an owner
// can still remove it.
public static class AppLimitDrafts
{
    public static IReadOnlyList<AppLimitDraft> Of(IReadOnlyDictionary<string, int> limits, IReadOnlyList<AdminCappedApp>? apps)
    {
        var listed = apps ?? [];
        return
        [
            .. listed.Select(app => new AppLimitDraft(app.Id, app.Name, app.AuthorName, true,
                limits.TryGetValue(app.Id, out var limit) ? limit : null)),
            .. limits.Where(limit => listed.All(app => app.Id != limit.Key)).OrderBy(limit => limit.Key, StringComparer.Ordinal)
                .Select(limit => new AppLimitDraft(limit.Key, limit.Key, null, false, limit.Value))
        ];
    }

    public static IReadOnlyDictionary<string, int> Set(IEnumerable<AppLimitDraft> drafts) =>
        drafts.Where(app => app.Limit is not null).ToDictionary(app => app.Id, app => app.Limit!.Value);
}

// Listed: one of the household's published apps as the apps server answers now; else a limit kept by id alone.
public sealed class AppLimitDraft(string id, string name, string? authorName, bool listed, int? limit)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string? AuthorName { get; } = authorName;
    public bool Listed { get; } = listed;
    public int? Limit { get; set; } = limit;
}