using Accounts.Admin;
using Accounts.ChatGpt;
using Accounts.Configuration;
using Accounts.Members;
using Accounts.OAuth;
using Accounts.Tunnels;
using Domain.Agents;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;

namespace Accounts.Internal;

// Each caller's own view of a household's configuration (.claude/rules/household-config.md), one
// route per view, each answered only to the callers it is for (InternalCallers) and for the
// household the caller proved (HouseholdProofs). A secret is unsealed into the view of the server it
// belongs to and left out of every other.
public static class HouseholdConfiguration
{
    public const string Path = "/household-config/";

    public static void Map(IEndpointRouteBuilder routes)
    {
        routes.MapPost(Path + HouseholdConfigProtocol.AgentView, async (
            HttpContext http, HouseholdConfigQuery query, HouseholdProofs proofs, HouseholdConfigStore store, MemberStore members,
            TunnelCredentialStore tunnels, ChatGptPlans chatGpt, ILogger<HouseholdConfigStore> logger, CancellationToken ct) =>
        {
            if (InternalCallers.Reading(http, HouseholdConfigProtocol.AgentView).Count == 0)
            {
                return InternalCallers.NotYours;
            }

            // The home by name is the home's id: the agent asks so before any turn told it the id.
            var proven = await proofs.AgentAsync(query, ct);
            if (proven is HouseholdProven.Household { Id: HouseholdConfigProtocol.HomeHousehold }
                && await store.HomeAsync(ct) is { } home)
            {
                proven = new HouseholdProven.Household(home.Id);
            }

            return await AnswerAsync(proven, store, logger, async household =>
                new AgentHouseholdConfig(
                    household.Id,
                    household.IsHome,
                    await SectionAsync(store, household, HouseholdSections.SettingsSchema, ct),
                    await SectionAsync(store, household, HouseholdSections.AgentsSchema, ct),
                    await SectionAsync(store, household, HouseholdSections.FeaturesSchema, ct),
                    await SectionAsync(store, household, HouseholdSections.SpacesSchema, ct),
                    (await SectionAsync(store, household, HouseholdSections.KeysSchema, ct)).OpenRouter?.ApiKey,
                    await members.DisabledAsync(household.Id, ct),
                    household.Suspended,
                    await tunnels.SetUpServersAsync(household.Id, ct),
                    (await SectionAsync(store, household, HouseholdSections.KeysSchema, ct)).Lemonade,
                    await chatGpt.PlanAsync(household, ct)), ct);
        });

        MapShared(routes, HouseholdConfigProtocol.SettingsView, (store, household, ct) =>
            SectionAsync(store, household, HouseholdSections.SettingsSchema, ct));
        MapShared(routes, HouseholdConfigProtocol.SpacesView, (store, household, ct) =>
            SectionAsync(store, household, HouseholdSections.SpacesSchema, ct));
        MapShared(routes, HouseholdConfigProtocol.AppAsksView, (store, household, ct) =>
            SectionAsync(store, household, HouseholdSections.AppAsksSchema, ct));
        MapShared(routes, HouseholdConfigProtocol.AppStorageView, (store, household, ct) =>
            SectionAsync(store, household, HouseholdSections.AppStorageSchema, ct));
        MapShared(routes, HouseholdConfigProtocol.AppsFeatureView, async (store, household, ct) =>
            new AppsFeature((await SectionAsync(store, household, HouseholdSections.FeaturesSchema, ct)).Apps));
        MapShared(routes, HouseholdConfigProtocol.IdealistaView, async (store, household, ct) =>
            (await SectionAsync(store, household, HouseholdSections.KeysSchema, ct)).Idealista);
        MapShared(routes, HouseholdConfigProtocol.AgentNamesView, async (store, household, ct) =>
            HouseholdAgents.Names(await SectionAsync(store, household, HouseholdSections.AgentsSchema, ct)) with
            {
                Paying = await PayingAsync(routes.ServiceProvider.GetRequiredService<ChatGptPlans>(), store, household, ct)
            });

        // A household's own web search, on its tunnel's credential: the key it asks Brave with, of the
        // household that credential was minted for and no other.
        routes.MapPost(Path + HouseholdConfigProtocol.BraveSearchView, async (
            HttpContext http, HouseholdConfigQuery query, HouseholdProofs proofs, HouseholdConfigStore store,
            ILogger<HouseholdConfigStore> logger, CancellationToken ct) =>
        {
            if (InternalCallers.Reading(http, HouseholdConfigProtocol.BraveSearchView).Count == 0
                || InternalCallers.Household(http) is not { } own)
            {
                return InternalCallers.NotYours;
            }

            return await AnswerAsync(await proofs.OwnWebSearchAsync(query, own, ct), store, logger, async household =>
                new HouseholdConfigAnswer<BraveSearchKey?>(
                    household.Id, (await SectionAsync(store, household, HouseholdSections.KeysSchema, ct)).BraveSearch), ct);
        });

        // Sugary's: the household's people, who an owner let read everyone's log and who uses Sugary. A person, not a
        // section, so the members are read rather than the configuration; nobody disabled is in it,
        // neither as a reader nor as a log to read.
        routes.MapPost(Path + HouseholdConfigProtocol.SugaryPeopleView, async (
            HttpContext http, HouseholdConfigQuery query, HouseholdProofs proofs, HouseholdConfigStore store, MemberStore members,
            ILogger<HouseholdConfigStore> logger, CancellationToken ct) =>
        {
            var callers = InternalCallers.Reading(http, HouseholdConfigProtocol.SugaryPeopleView);
            if (callers.Count == 0)
            {
                return InternalCallers.NotYours;
            }

            return await AnswerAsync(await proofs.SharedAsync(query, callers, ct), store, logger, async household =>
                new HouseholdConfigAnswer<HouseholdSugaryPeople>(household.Id, new HouseholdSugaryPeople([
                    .. (await members.ListAsync(household.Id, ct))
                        .Where(m => !m.Disabled)
                        .Select(m => new SugaryPerson(m.Id, m.DisplayName, m.ReadsSugaryLogs, m.UsesSugary))
                ])), ct);
        });

        // The chat hub's: the household's people by name, for the topic list's person filter. A person,
        // not a section, as Sugary's is; a disabled member stays named, since their topics are kept.
        routes.MapPost(Path + HouseholdConfigProtocol.MemberNamesView, async (
            HttpContext http, HouseholdConfigQuery query, HouseholdProofs proofs, HouseholdConfigStore store, MemberStore members,
            ILogger<HouseholdConfigStore> logger, CancellationToken ct) =>
        {
            var callers = InternalCallers.Reading(http, HouseholdConfigProtocol.MemberNamesView);
            if (callers.Count == 0)
            {
                return InternalCallers.NotYours;
            }

            return await AnswerAsync(await proofs.SharedAsync(query, callers, ct), store, logger, async household =>
                new HouseholdConfigAnswer<HouseholdMemberNames>(household.Id, new HouseholdMemberNames([
                    .. (await members.ListAsync(household.Id, ct)).Select(m => new HouseholdMemberName(m.Id, m.DisplayName))
                ])), ct);
        });

        // OpenRouter refused a household's own key in a turn: marked rejected and asked about again
        // (KeysAdmin), so its owner sees it on the keys page. The agent names the household as for its
        // own view; nothing of the key travels.
        routes.MapPost(Path + HouseholdConfigProtocol.OpenRouterKeyRefused, async (
            HttpContext http, HouseholdConfigQuery query, HouseholdProofs proofs, KeysAdmin keys, CancellationToken ct) =>
        {
            if (InternalCallers.Reading(http, HouseholdConfigProtocol.OpenRouterKeyRefused).Count == 0)
            {
                return InternalCallers.NotYours;
            }

            switch (await proofs.AgentAsync(query, ct))
            {
                case HouseholdProven.Refused refused:
                    return Results.Json(refused.Refusal, statusCode: refused.Status);
                case HouseholdProven.Household household:
                    await keys.InUseRejectedAsync(household.Id, ct);
                    return Results.NoContent();
                default:
                    return Results.NotFound();
            }
        });

        // The home's ChatGPT plan's access token, lent to the agent for the calls it pays for: proven as the
        // agent's own view is, since SexyTime's server holds the agent's credential too.
        routes.MapPost(Path + HouseholdConfigProtocol.ChatGptPlanToken, async (
            HttpContext http, ChatGptPlanTokenQuery query, HouseholdProofs proofs, HouseholdConfigStore store, ChatGptPlans chatGpt,
            ILogger<HouseholdConfigStore> logger, CancellationToken ct) =>
        {
            if (InternalCallers.Reading(http, HouseholdConfigProtocol.ChatGptPlanToken).Count == 0)
            {
                return InternalCallers.NotYours;
            }

            var proven = await proofs.AgentAsync(new HouseholdConfigQuery(query.HouseholdId, query.CallToken), ct);
            if (proven is HouseholdProven.Refused refused)
            {
                return Results.Json(refused.Refusal, statusCode: refused.Status);
            }

            try
            {
                return await store.HouseholdAsync(query.HouseholdId, ct) is { IsHome: true } home
                       && await chatGpt.TokenAsync(home.Id, query.Refused, ct) is { } token
                    ? Results.Ok(token)
                    : Results.NotFound(new HouseholdConfigRefused(
                        HouseholdConfigRefusal.NoChatGptPlan, "the household is signed in to no ChatGPT plan"));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                                       && (OAuthProvider.Unreachable(ex) || ex is OAuthRefusedException or HouseholdSecretsUnavailableException))
            {
                logger.LogWarning("The ChatGPT plan's token could not be answered: {Reason}", ex.Message);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });

        // Every household and its people, asked with no household: the agent's dreaming walks them, with
        // nobody's call behind it. No secret is in it.
        routes.MapPost(Path + HouseholdConfigProtocol.PeopleView, async (
            HttpContext http, HouseholdConfigQuery query, HouseholdProofs proofs, HouseholdConfigStore store, CancellationToken ct) =>
        {
            if (InternalCallers.Reading(http, HouseholdConfigProtocol.PeopleView).Count == 0)
            {
                return InternalCallers.NotYours;
            }

            return await proofs.AgentItselfAsync(query, ct) is { } refused
                ? Results.Json(refused.Refusal, statusCode: refused.Status)
                : Results.Ok(new HouseholdPeople(await store.PeopleAsync(ct)));
        });

        // Every household's own Lemonade box, asked by the agent on its own token: it discovers each
        // one's models for its household's picker with no call behind it. A household whose secrets do
        // not open is left out rather than taking every other household's box down with it.
        routes.MapPost(Path + HouseholdConfigProtocol.LemonadeBoxesView, async (
            HttpContext http, HouseholdConfigQuery query, HouseholdProofs proofs, HouseholdConfigStore store,
            ILogger<HouseholdConfigStore> logger, CancellationToken ct) =>
        {
            if (InternalCallers.Reading(http, HouseholdConfigProtocol.LemonadeBoxesView).Count == 0)
            {
                return InternalCallers.NotYours;
            }

            if (await proofs.AgentItselfAsync(query, ct) is { } refused)
            {
                return Results.Json(refused.Refusal, statusCode: refused.Status);
            }

            var boxes = new List<HouseholdLemonadeBox>();
            foreach (var household in await store.HouseholdsWithAsync(HouseholdSections.Keys, ct))
            {
                try
                {
                    if ((await store.ReadAsync(household, HouseholdSections.KeysSchema, ct))?.Lemonade is { } box)
                    {
                        boxes.Add(new HouseholdLemonadeBox(household, box));
                    }
                }
                catch (HouseholdSecretsUnavailableException ex)
                {
                    logger.LogWarning("Left household {Household}'s Lemonade box out: {Reason}", household, ex.Message);
                }
            }

            return Results.Ok(new HouseholdLemonadeBoxes(boxes));
        });

        // Which households turn Sugary off, whom it is off for and whom nothing runs for, asked with no household and no proof:
        // Sugary's glucose poller, watch engine and pen reminders wake for nobody's request, so nothing they
        // hold could prove one. The ids alone: of households that saved their features (one that never did
        // has Sugary on, its default), of people an owner has not turned Sugary on for, and of people disabled or
        // suspended with their household.
        routes.MapPost(Path + HouseholdConfigProtocol.SugaryOffView, async (
            HttpContext http, HouseholdConfigStore store, MemberStore members, CancellationToken ct) =>
        {
            if (InternalCallers.Reading(http, HouseholdConfigProtocol.SugaryOffView).Count == 0)
            {
                return InternalCallers.NotYours;
            }

            var off = new List<string>();
            foreach (var household in await store.HouseholdsWithAsync(HouseholdSections.Features, ct))
            {
                if ((await store.ReadAsync(household, HouseholdSections.FeaturesSchema, ct)) is { Sugary: false })
                {
                    off.Add(household);
                }
            }

            return Results.Ok(new HouseholdsWithSugaryOff(off,
                [.. (await members.WithoutSugaryAsync(ct)).Select(p => new Account(p.TenantId, p.UserId))],
                [.. (await members.StoppedAsync(ct)).Select(p => new Account(p.TenantId, p.UserId))]));
        });

        // Every household's bots, asked with no household: the Telegram server polls them from its
        // start, before any call could prove one. A household whose secrets do not open is left out
        // rather than taking every other household's bots down with it.
        routes.MapPost(Path + HouseholdConfigProtocol.TelegramBotsView, async (
            HttpContext http, HouseholdConfigStore store, ILogger<HouseholdConfigStore> logger, CancellationToken ct) =>
        {
            if (InternalCallers.Reading(http, HouseholdConfigProtocol.TelegramBotsView).Count == 0)
            {
                return InternalCallers.NotYours;
            }

            var households = await store.HouseholdsWithAsync(HouseholdSections.Keys, ct);
            var bots = new List<HouseholdTelegramBot>();
            foreach (var household in households)
            {
                try
                {
                    var keys = await store.ReadAsync(household, HouseholdSections.KeysSchema, ct);
                    bots.AddRange((keys?.TelegramBots ?? new Dictionary<string, TelegramBotKey>())
                        .Select(bot => new HouseholdTelegramBot(household, bot.Key, bot.Value.Token)));
                }
                catch (HouseholdSecretsUnavailableException ex)
                {
                    logger.LogWarning("Left household {Household}'s Telegram bots out: {Reason}", household, ex.Message);
                }
            }

            return Results.Ok(new HouseholdTelegramBots(bots));
        });
    }

    // What the household pays with, for its pickers. Left unsaid where its secrets do not open, so a
    // household is not shown without its agents for it: its turns are refused in their own words.
    private static async Task<HouseholdPaying?> PayingAsync(
        ChatGptPlans chatGpt, HouseholdConfigStore store, ConfiguredHousehold household, CancellationToken ct)
    {
        try
        {
            return new HouseholdPaying(
                (await SectionAsync(store, household, HouseholdSections.KeysSchema, ct)).OpenRouter is not null,
                household.IsHome,
                await chatGpt.PlanAsync(household, ct));
        }
        catch (HouseholdSecretsUnavailableException)
        {
            return null;
        }
    }

    private static void MapShared<T>(
        IEndpointRouteBuilder routes, string view, Func<HouseholdConfigStore, ConfiguredHousehold, CancellationToken, Task<T>> read) =>
        routes.MapPost(Path + view, async (
            HttpContext http, HouseholdConfigQuery query, HouseholdProofs proofs, HouseholdConfigStore store,
            ILogger<HouseholdConfigStore> logger, CancellationToken ct) =>
        {
            var callers = InternalCallers.Reading(http, view);
            if (callers.Count == 0)
            {
                return InternalCallers.NotYours;
            }

            return await AnswerAsync(await proofs.SharedAsync(query, callers, ct), store, logger, async household =>
                new HouseholdConfigAnswer<T>(household.Id, await read(store, household, ct)), ct);
        });

    private static async Task<IResult> AnswerAsync<T>(
        HouseholdProven proven, HouseholdConfigStore store, ILogger logger, Func<ConfiguredHousehold, Task<T>> view,
        CancellationToken ct)
    {
        if (proven is HouseholdProven.Refused refused)
        {
            return Results.Json(refused.Refusal, statusCode: refused.Status);
        }

        var id = ((HouseholdProven.Household)proven).Id;
        if (await store.HouseholdAsync(id, ct) is not { } household)
        {
            return Results.NotFound(new HouseholdConfigRefused(HouseholdConfigRefusal.UnknownHousehold, $"there is no household {id}"));
        }

        try
        {
            return Results.Ok(await view(household));
        }
        catch (HouseholdSecretsUnavailableException ex)
        {
            logger.LogError("Could not answer household {Household}'s configuration: {Reason}", household.Id, ex.Message);
            return Results.Json(new HouseholdConfigRefused(HouseholdConfigRefusal.SecretsUnavailable, ex.Message),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    // The household exists — the answer checked — so the section always reads, if only as its defaults.
    private static async Task<T> SectionAsync<T>(
        HouseholdConfigStore store, ConfiguredHousehold household, SectionSchema<T> schema, CancellationToken ct) where T : class =>
        await store.ReadAsync(household.Id, schema, ct)
        ?? throw new InvalidOperationException($"household {household.Id} went away while its configuration was read");
}