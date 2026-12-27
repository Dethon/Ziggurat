using Accounts.Announcements;
using Accounts.Links;
using Accounts.Members;
using Accounts.People;
using Accounts.Sessions;
using Accounts.Settings;
using Accounts.Store;
using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using Microsoft.AspNetCore.Mvc;

namespace Accounts.Admin;

// The household's people as its owners manage them, over the stores the members page already uses:
// an invite (a passkey link, also redeemed in Telegram), a member's role, sees-all, Sugary and WebChat, disabling and
// re-enabling a member, and a recovery link for one. A link is shown in the answer that minted it and
// nowhere else — only its hash is kept, and the change log names whom it was for, never any of it.
//
// Disabling ends the member's sessions and makes them nobody to every store that vouches for a
// person (sessions, links, Telegram, voice), and is announced as a change of the household's people,
// so the agent drops the view that says who is disabled and refuses their turns and fires from the
// next one on. Their data stays: re-enabling is one column.
public static class HouseholdMembersAdmin
{
    private static readonly AdminRefusal _nobody = new("There is nobody like that in the household.", []);

    private static readonly AdminRefusal _lastOwner = new(
        "The household's last owner stays an enabled owner: make someone else an owner first.", []);

    private static readonly AdminRefusal _disabledLink = new("A disabled member's link would open nothing: re-enable them first.", []);

    private static readonly AdminRefusal _ownersChat = new(
        "An owner's WebChat stays on: the household's admin area is in it. Make them a member first.", []);

    private static readonly AdminRefusal _operator = new(
        "The operator's account is the deployment's: they manage it with the accounts container's command.", []);

    public static void Map(RouteGroupBuilder household)
    {
        household.MapGet(AdminApi.Under(AdminProtocol.Household, AdminProtocol.Members), async (AdminCaller caller, MemberStore store, CancellationToken ct) =>
            Results.Ok(await AnswerAsync(store, caller, ct)));

        household.MapPost(AdminApi.Under(AdminProtocol.Household, AdminProtocol.MemberInvites), async (
            AdminCaller caller, [FromBody] MemberInvite? invite, HttpContext http, LinkStore links, AdminLog log,
            AccountsSettings settings, CancellationToken ct) =>
        {
            var name = invite?.DisplayName?.Trim() ?? "";
            var problems = new[]
            {
                name.Length is 0 or > Profile.DisplayNameLength
                    ? $"a display name is 1 to {Profile.DisplayNameLength} characters"
                    : null,
                RoleOf(invite?.Role) is null ? $"a role is {AdminMember.Owner} or {AdminMember.Member}" : null
            }.OfType<string>().ToList();
            if (problems.Count > 0)
            {
                return Results.BadRequest(new AdminRefusal("No invite was made.", problems));
            }

            var role = RoleOf(invite!.Role)!.Value;
            var issued = await links.MintInviteAsync(caller.HouseholdId, caller.UserId, name, role, ct);
            await log.RecordAsync(http, caller, $"Invited somebody as {(role == Role.Owner ? "an owner" : "a member")}", ct);
            var deepLink = settings.Telegram.DeepLink(issued.Token);
            return Results.Ok(new AdminSaved<MemberLink>(new MemberLink(
                issued.Url.ToString(), issued.ExpiresAt, deepLink, deepLink is null ? $"/start {issued.Token}" : null)));
        });

        // Shown once, as the command the group is sent once the bot is in it: only its hash is kept.
        household.MapPost(AdminApi.Under(AdminProtocol.Household, AdminProtocol.MemberTelegramGroups), async (
            AdminCaller caller, HttpContext http, LinkStore links, AdminLog log, CancellationToken ct) =>
        {
            var code = await links.MintGroupCodeAsync(caller.HouseholdId, caller.UserId, ct);
            await log.RecordAsync(http, caller, "Minted a Telegram group code", ct);
            return Results.Ok(new AdminSaved<TelegramGroupCode>(new TelegramGroupCode($"/bind {code.Code}", code.ExpiresAt)));
        });

        household.MapPut(AdminApi.Under(AdminProtocol.Household, AdminProtocol.MemberRoute), async (
            AdminCaller caller, string userId, [FromBody] MemberEdit? edit, HttpContext http, MemberStore store, AdminLog log,
            RedisAnnouncer announcer, CancellationToken ct) =>
        {
            if (edit is null || edit.ChangesNothing)
            {
                return Results.BadRequest(new AdminRefusal(
                    "Nothing was changed: send a role, sees-all, reads-Sugary-logs, uses-Sugary, uses-WebChat, or any of them.", []));
            }

            var role = edit.Role is null ? null : RoleOf(edit.Role);
            if (edit.Role is not null && role is null)
            {
                return Results.BadRequest(new AdminRefusal("Nothing was changed.", [$"a role is {AdminMember.Owner} or {AdminMember.Member}"]));
            }

            if (await FindAsync(store, caller, userId, ct) is not { } before)
            {
                return Results.NotFound(_nobody);
            }

            // Not by another owner, as disabling them is not (user's decision, 2026-12-27).
            if (role is { } theirs && theirs != before.Role && before.IsOperator && caller.UserId != userId)
            {
                return Results.Json(_operator, statusCode: StatusCodes.Status403Forbidden);
            }

            // Checked before anything is written: an owner, or one this save makes, keeps WebChat.
            if (edit.UsesWebChat is false && ((role ?? before.Role) == Role.Owner || before.IsOperator))
            {
                return Results.BadRequest(_ownersChat);
            }

            if (role is { } changedRole && await store.ChangeRoleAsync(caller.HouseholdId, userId, changedRole, ct) == RoleChange.LastOwner)
            {
                return Results.BadRequest(_lastOwner);
            }

            if (edit.SeesAll is { } seesAll)
            {
                await store.SetSeesAllConversationsAsync(caller.HouseholdId, userId, seesAll, ct);
            }

            if (edit.ReadsSugaryLogs is { } readsSugaryLogs)
            {
                await store.SetReadsSugaryLogsAsync(caller.HouseholdId, userId, readsSugaryLogs, ct);
            }

            if (edit.UsesSugary is { } usesSugary)
            {
                await store.SetUsesSugaryAsync(caller.HouseholdId, userId, usesSugary, ct);
            }

            if (edit.UsesWebChat is { } usesWebChat)
            {
                await store.SetUsesWebChatAsync(caller.HouseholdId, userId, usesWebChat, ct);
            }

            var after = (await FindAsync(store, caller, userId, ct))!;
            var changed = AdminLog.Changed(
                ("role", before.Role != after.Role), ("sees all conversations", before.SeesAllConversations != after.SeesAllConversations),
                ("reads everyone's Sugary log", before.ReadsSugaryLogs != after.ReadsSugaryLogs),
                ("uses Sugary", before.UsesSugary != after.UsesSugary), ("uses WebChat", before.UsesWebChat != after.UsesWebChat));
            if (changed.Count == 0)
            {
                await log.RecordAsync(http, caller, $"Saved member {userId} unchanged", ct);
                return Results.Ok(new AdminSaved<AdminMembers>(await AnswerAsync(store, caller, ct)));
            }

            // What the person may see and do changed, which the chat hub reads off a connection's own
            // assertion: announced as the people changing, so it tells the household's open pages, and
            // every reader of the household's views (Sugary's people among them) drops what it kept.
            return await AnnouncedAsync(http, caller, store, log, announcer,
                $"Changed member {userId}'s {string.Join(", ", changed)}", ct);
        });

        household.MapPost(AdminApi.Under(AdminProtocol.Household, AdminProtocol.DisableMemberRoute), async (
            AdminCaller caller, string userId, HttpContext http, MemberStore store, AdminLog log, RedisAnnouncer announcer,
            SessionEndings endings, CancellationToken ct) =>
        {
            switch (await store.DisableAsync(caller.HouseholdId, userId, ct))
            {
                case Disabling.NotFound:
                    return Results.NotFound(_nobody);
                case Disabling.Operator:
                    return Results.Json(_operator, statusCode: StatusCodes.Status403Forbidden);
                case Disabling.LastOwner:
                    return Results.BadRequest(_lastOwner);
            }

            // Their open pages are told twice over: the people changing renews every page of the
            // household, and their sessions ending closes theirs whatever its page does with that.
            await endings.TellAsync(caller.HouseholdId, userId, ct);
            return await AnnouncedAsync(http, caller, store, log, announcer, $"Disabled member {userId}", ct);
        });

        household.MapPost(AdminApi.Under(AdminProtocol.Household, AdminProtocol.EnableMemberRoute), async (
            AdminCaller caller, string userId, HttpContext http, MemberStore store, AdminLog log, RedisAnnouncer announcer,
            CancellationToken ct) =>
            await store.EnableAsync(caller.HouseholdId, userId, ct)
                ? await AnnouncedAsync(http, caller, store, log, announcer, $"Re-enabled member {userId}", ct)
                : Results.NotFound(_nobody));

        // Not for the operator, as on the members page: their way back in is the container command,
        // and an owner who could mint them a link could take the deployment's dashboard. Not for a
        // disabled member either, which the link store refuses for every way a link is minted.
        household.MapPost(AdminApi.Under(AdminProtocol.Household, AdminProtocol.MemberRecoveryRoute), async (
            AdminCaller caller, string userId, HttpContext http, MemberStore store, LinkStore links, AdminLog log,
            CancellationToken ct) =>
        {
            switch (await FindAsync(store, caller, userId, ct))
            {
                case null:
                    return Results.NotFound(_nobody);
                case { IsOperator: true }:
                    return Results.Json(_operator, statusCode: StatusCodes.Status403Forbidden);
            }

            switch (await links.MintRecoveryAsync(caller.HouseholdId, caller.UserId, userId, ct))
            {
                case RecoveryMint.Minted { Link: var link }:
                    await log.RecordAsync(http, caller, $"Minted a recovery link for member {userId}", ct);
                    return Results.Ok(new AdminSaved<MemberLink>(new MemberLink(link.Url.ToString(), link.ExpiresAt)));
                case RecoveryMint.Disabled:
                    return Results.BadRequest(_disabledLink);
                default:
                    return Results.NotFound(_nobody);
            }
        });
    }

    // The change stood whether or not the agent heard of it; it is recorded either way, and the owner
    // is told when the agent may take up to its view's lifetime to see it.
    private static async Task<IResult> AnnouncedAsync(
        HttpContext http, AdminCaller caller, MemberStore store, AdminLog log, RedisAnnouncer announcer, string summary,
        CancellationToken ct)
    {
        var notTold = await announcer.AnnounceAsync(HouseholdConfigProtocol.SavedChannel,
            new HouseholdConfigSaved(caller.HouseholdId, HouseholdConfigProtocol.PeopleChanged), ct);
        await log.RecordAsync(http, caller, summary, ct);
        return Results.Ok(new AdminSaved<AdminMembers>(await AnswerAsync(store, caller, ct), notTold is null ? null : AdminSections.NotToldWarning));
    }

    private static async Task<Member?> FindAsync(MemberStore store, AdminCaller caller, string userId, CancellationToken ct) =>
        (await store.ListAsync(caller.HouseholdId, ct)).FirstOrDefault(m => m.Id == userId);

    private static async Task<AdminMembers> AnswerAsync(MemberStore store, AdminCaller caller, CancellationToken ct) =>
        new([
            .. (await store.ListAsync(caller.HouseholdId, ct)).Select(m => new AdminMember(
                m.Id, m.DisplayName, m.Role == Role.Owner ? AdminMember.Owner : AdminMember.Member, m.IsOperator,
                m.SeesAllConversations, m.Disabled, m.ReadsSugaryLogs, m.UsesSugary, m.UsesWebChat))
        ]);

    private static Role? RoleOf(string? role) => role switch
    {
        AdminMember.Owner => Role.Owner,
        AdminMember.Member => Role.Member,
        _ => null
    };
}