using Accounts.ChatGpt;
using Accounts.Configuration;
using Accounts.OAuth;
using Domain.DTOs.Admin;

namespace Accounts.Admin;

// The home's ChatGPT plan, connected by its owners on the keys page: they continue on OpenAI's page and
// paste back the address it sent them to, since that address is their own machine's and reaches no
// deployment. The home's alone (the deployment's operator chose whose plan pays, and for whom).
public static class ChatGptPlanAdmin
{
    public static void Map(RouteGroupBuilder household)
    {
        household.MapPost(AdminApi.Under(AdminProtocol.Household, AdminProtocol.ChatGptPlanStart),
            (AdminCaller caller, ChatGptSignInStart? start, ChatGptPlans plans, HouseholdConfigStore store, CancellationToken ct) =>
                AnswerAsync(caller, store, async () => Results.Ok(new ChatGptSignInPage(
                    await plans.StartAsync(caller.HouseholdId, caller.UserId, start?.AnotherAccount == true, ct))), ct));

        household.MapPost(AdminApi.Under(AdminProtocol.Household, AdminProtocol.ChatGptPlanFinish),
            (AdminCaller caller, ChatGptSignInFinish? finish, HttpContext http, ChatGptPlans plans, HouseholdConfigStore store,
                KeysAdmin keys, AdminLog log, CancellationToken ct) =>
                AnswerAsync(caller, store, async () =>
                {
                    var notTold = await plans.FinishAsync(caller.HouseholdId, caller.UserId, finish?.Address, ct);
                    return await SavedAsync("Connected a ChatGPT plan", notTold is null ? null : KeysAdmin.NotToldWarning,
                        caller, http, keys, log, ct);
                }, ct));

        household.MapPost(AdminApi.Under(AdminProtocol.Household, AdminProtocol.ChatGptPlanCheck),
            (AdminCaller caller, HttpContext http, ChatGptPlans plans, HouseholdConfigStore store, KeysAdmin keys, AdminLog log,
                CancellationToken ct) =>
                AnswerAsync(caller, store, async () => await plans.CheckAsync(caller.HouseholdId, ct)
                    ? await SavedAsync("Checked the ChatGPT plan",
                        // A check may find it ended, which is no "it works".
                        (await keys.ViewAsync(caller.HouseholdId, ct))?.ChatGptPlan?.Reason, caller, http, keys, log, ct)
                    : Results.NotFound(new AdminRefusal("No ChatGPT plan is connected to check.", [])), ct));

        household.MapPut(AdminApi.Under(AdminProtocol.Household, AdminProtocol.ChatGptPlan),
            (AdminCaller caller, ChatGptPlanEdit? edit, HttpContext http, ChatGptPlans plans, HouseholdConfigStore store,
                KeysAdmin keys, AdminLog log, CancellationToken ct) =>
                AnswerAsync(caller, store, async () =>
                {
                    if (edit?.AllowsOpenRouter is not { } allows)
                    {
                        return Results.BadRequest(new AdminRefusal("Say whether OpenRouter may answer for OpenAI's models.", []));
                    }

                    var (was, notTold) = await plans.AllowOpenRouterAsync(caller.HouseholdId, allows, ct);
                    return was
                        ? await SavedAsync("Changed whether OpenRouter answers for the ChatGPT plan",
                            notTold is null ? null : KeysAdmin.NotToldWarning, caller, http, keys, log, ct)
                        : Results.NotFound(new AdminRefusal("No ChatGPT plan is connected.", []));
                }, ct));

        household.MapDelete(AdminApi.Under(AdminProtocol.Household, AdminProtocol.ChatGptPlan),
            (AdminCaller caller, HttpContext http, ChatGptPlans plans, HouseholdConfigStore store, KeysAdmin keys, AdminLog log,
                CancellationToken ct) =>
                AnswerAsync(caller, store, async () =>
                {
                    var (was, confirmed, notTold) = await plans.DisconnectAsync(caller.HouseholdId, ct);
                    if (!was)
                    {
                        return Results.Ok(new AdminSaved<HouseholdKeys>((await keys.ViewAsync(caller.HouseholdId, ct))!));
                    }

                    string?[] warnings =
                    [
                        confirmed
                            ? null
                            : "Disconnected here, but OpenAI did not confirm it: remove Ziggurat in ChatGPT's settings too.",
                        notTold is null ? null : KeysAdmin.NotToldWarning
                    ];
                    var warning = string.Join(" ", warnings.OfType<string>());
                    return await SavedAsync("Disconnected the ChatGPT plan", warning.Length == 0 ? null : warning,
                        caller, http, keys, log, ct);
                }, ct));
    }

    private static async Task<IResult> SavedAsync(
        string summary, string? warning, AdminCaller caller, HttpContext http, KeysAdmin keys, AdminLog log, CancellationToken ct)
    {
        await log.RecordAsync(http, caller, summary, ct);
        return Results.Ok(new AdminSaved<HouseholdKeys>((await keys.ViewAsync(caller.HouseholdId, ct))!, warning));
    }

    private static async Task<IResult> AnswerAsync(
        AdminCaller caller, HouseholdConfigStore store, Func<Task<IResult>> answer, CancellationToken ct)
    {
        if (await store.HouseholdAsync(caller.HouseholdId, ct) is not { IsHome: true })
        {
            return Results.Json(new AdminRefusal("Only the home household connects a ChatGPT plan.", []),
                statusCode: StatusCodes.Status403Forbidden);
        }

        try
        {
            return await answer();
        }
        catch (ChatGptSignInException ex)
        {
            return Results.BadRequest(new AdminRefusal(ex.Message, []));
        }
        catch (HouseholdSecretsUnavailableException)
        {
            return KeysAdmin.SecretsUnavailable();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (OAuthProvider.Unreachable(ex) || ex is OAuthRefusedException))
        {
            return Results.Json(
                new AdminRefusal("OpenAI could not be asked just now, so nothing was changed: try again in a moment.", []),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}