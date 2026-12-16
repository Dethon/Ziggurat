using System.Text.Json;
using System.Text.Json.Nodes;
using Accounts.Configuration;
using Accounts.Members;
using Domain.Apps;
using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using Microsoft.AspNetCore.Mvc;

namespace Accounts.Admin;

// The household's limits on its built apps, each read and saved by its owners as its section whole — the daily
// caps on their asks (a household default and each app's own) and each app's own storage — through the same save
// and rules as the operator's set-household-config, announced, so the apps server reads them again. Beyond the
// section's rules: an app's own limit is set only for one of the household's published apps, as the apps server
// lists them now (HouseholdAppsClient, asked as the spaces page asks it). Its not answering costs only an app's
// limit set or changed: the page still loads, and the rest or a removal still saves. An app's limit left as
// loaded is never checked again, so an app since deleted blocks no other save.
public static class HouseholdAppLimitsAdmin
{
    public static void Map(RouteGroupBuilder household)
    {
        Map(household, new AppLimits<AppAsksSection, AdminAppAsks>(
            AdminProtocol.AppAsks, HouseholdSections.AppAsksSchema, "app caps", "app asks", "daily cap",
            caps => caps.Apps, caps => caps.DailyCap, (caps, apps) => new AdminAppAsks(caps, apps)));
        Map(household, new AppLimits<AppStorageSection, AdminAppStorage>(
            AdminProtocol.AppStorage, HouseholdSections.AppStorageSchema, "storage limits", "app storage", "storage limit",
            storage => storage.Apps, _ => null, (storage, apps) => new AdminAppStorage(storage, apps)));
    }

    // One section of per-app limits: what it is called on the page and in the change log, an app's own limits in
    // it, and the household's default when it has one.
    private sealed record AppLimits<TSection, TAnswer>(
        string Route, SectionSchema<TSection> Schema, string Plural, string SectionName, string Limit,
        Func<TSection, IReadOnlyDictionary<string, int>> AppsOf, Func<TSection, int?> HouseholdOf,
        Func<TSection, IReadOnlyList<AdminCappedApp>?, TAnswer> Answer) where TSection : class
    {
        public string NotSaved => $"The {Plural} were not saved.";
    }

    private static void Map<TSection, TAnswer>(RouteGroupBuilder household, AppLimits<TSection, TAnswer> limits)
        where TSection : class
    {
        var path = AdminApi.Under(AdminProtocol.Household, limits.Route);
        var notASection = new AdminRefusal($"The {limits.Plural} were not saved: send them as the {limits.SectionName} section.", []);

        household.MapGet(path, async (
                AdminCaller caller, HouseholdConfigStore store, MemberStore members, HouseholdAppsClient apps, CancellationToken ct) =>
            await store.ReadAsync(caller.HouseholdId, limits.Schema, ct) is { } section
                ? Results.Ok(await AnswerAsync(limits, section, await HouseholdPublishedApps.ReadAsync(store, apps, caller, ct), members, caller, ct))
                : Results.NotFound());

        household.MapPut(path, async (
            AdminCaller caller, [FromBody] JsonObject? document, HttpContext http, HouseholdConfigStore store, MemberStore members,
            HouseholdAppsClient apps, AdminLog log, CancellationToken ct) =>
        {
            if (document is null)
            {
                return Results.BadRequest(notASection);
            }

            if (await store.ReadAsync(caller.HouseholdId, limits.Schema, ct) is not { } before)
            {
                return Results.NotFound();
            }

            // An app's limit is merged by its id, the object's own key: another owner's limit of another app set,
            // changed or removed since this page was opened stands beside this page's own.
            var merged = AdminSections.Merged(document, limits.Schema.Write(before));
            if (merged.Conflicts.Count > 0)
            {
                return AdminSections.Conflict(limits.NotSaved, merged, conflicted => Named(limits, conflicted));
            }

            if (Section<TSection>(merged.Value!.AsObject()) is not { } sent)
            {
                return Results.BadRequest(notASection);
            }

            var was = limits.AppsOf(before);
            var changed = limits.AppsOf(sent).Where(app => !was.TryGetValue(app.Key, out var limit) || limit != app.Value)
                .Select(app => app.Key).ToList();
            // Asked whatever the save holds, since the answer is what the page shows next: the apps it may limit.
            var published = await HouseholdPublishedApps.ReadAsync(store, apps, caller, ct);
            if (changed.Count > 0 && published is null)
            {
                return Results.Json(new AdminRefusal(AdminSpaces.AppsUnavailableMessage, []),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var problems = changed.Where(app => BuiltAppId.IsValid(app) && published!.All(p => p.Id != app))
                .Select(app => $"App {app} is none of the household's published apps, so it has no {limits.Limit} of its own.").ToList();
            if (problems.Count > 0)
            {
                return Results.BadRequest(new AdminRefusal(limits.NotSaved, problems));
            }

            return await AdminSections.AnswerAsync(
                await store.SaveAsync(caller.HouseholdId, limits.Schema, limits.Schema.Write(sent), ct),
                limits.NotSaved,
                async saved =>
                {
                    var after = (await store.ReadAsync(caller.HouseholdId, limits.Schema, ct))!;
                    await log.RecordAsync(http, caller, Summary(limits, before, after), ct);
                    return Results.Ok(new AdminSaved<TAnswer>(
                        await AnswerAsync(limits, after, published, members, caller, ct), AdminSections.Warning(saved)));
                });
        });
    }

    private static string Named<TSection, TAnswer>(AppLimits<TSection, TAnswer> limits, IReadOnlyList<string> path)
        where TSection : class => path switch
        {
            ["apps", var app, ..] => $"app {app}'s {limits.Limit}",
            ["dailyCap", ..] => $"the household's {limits.Limit}",
            _ => $"the {limits.Plural}"
        };

    // Strict, as a stored section is read: a misspelt field is refused rather than dropped. An app whose limit one
    // page removed comes out of the merge as a null, which is no limit: gone, as the page meant.
    private static TSection? Section<TSection>(JsonObject document) where TSection : class
    {
        document.Remove(SectionSchema.VersionProperty);
        if (document["apps"] is JsonObject apps)
        {
            apps.Where(app => app.Value is null).Select(app => app.Key).ToList().ForEach(app => apps.Remove(app));
        }

        try
        {
            return document.Deserialize<TSection>(SectionSchema.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<TAnswer> AnswerAsync<TSection, TAnswer>(AppLimits<TSection, TAnswer> limits,
        TSection section, IReadOnlyList<PublishedApp>? published, MemberStore members, AdminCaller caller, CancellationToken ct)
        where TSection : class
    {
        if (published is null)
        {
            return limits.Answer(section, null);
        }

        var authorOf = await HouseholdPublishedApps.AuthorNamesAsync(published, members, caller, ct);
        return limits.Answer(section,
            [.. published.Select(app => new AdminCappedApp(app.Id, app.Name, app.AccentColor, authorOf(app), app.Url))]);
    }

    // What changed, named by app id, never a limit's value.
    private static string Summary<TSection, TAnswer>(AppLimits<TSection, TAnswer> limits, TSection before, TSection after)
        where TSection : class
    {
        var (was, now) = (limits.AppsOf(before), limits.AppsOf(after));
        var clauses = Changed($"the household's {limits.Limit}", limits.HouseholdOf(before), limits.HouseholdOf(after))
            .Concat(was.Keys.Union(now.Keys).Order(StringComparer.Ordinal)
                .SelectMany(app => Changed($"app {app}'s {limits.Limit}",
                    was.TryGetValue(app, out var old) ? old : null,
                    now.TryGetValue(app, out var @new) ? @new : null)))
            .ToList();
        var summary = clauses.Count == 0 ? $"saved the {limits.Plural} unchanged" : string.Join("; ", clauses);
        return char.ToUpperInvariant(summary[0]) + summary[1..];
    }

    private static IEnumerable<string> Changed(string what, int? before, int? after) => (before, after) switch
    {
        (null, null) => [],
        (null, _) => [$"set {what}"],
        (_, null) => [$"removed {what}"],
        _ when before != after => [$"changed {what}"],
        _ => []
    };
}