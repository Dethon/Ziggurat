using Accounts.Configuration;
using Accounts.Links;
using Accounts.Mailboxes;
using Accounts.Members;
using Accounts.Passkeys;
using Accounts.People;
using Accounts.Sessions;
using Accounts.Settings;
using Accounts.Store;
using Accounts.Tunnels;
using Domain.DTOs.Household;
using Domain.DTOs.Tunnel;

namespace Accounts.Pages;

// A person's own page: the name and picture they show the household; the passkeys they hold and the
// devices they are signed in on, each revocable; adding a passkey; the code that links their
// Telegram; the mailboxes they linked (MailboxPages); the command that enrolls their voice; and who
// in the household sees every conversation, which everyone in it may know.
public sealed class AccountPage(
    PageGuard guard,
    SessionStore sessions,
    PasskeyStore passkeys,
    MemberStore members,
    PersonStore people,
    LinkStore links,
    TelegramLinks telegram,
    HouseholdClock zones,
    AccountsClock clock,
    HouseholdConfigStore configuration,
    TunnelCredentialStore tunnels,
    MailboxSignIns mailboxes,
    SessionEndings endings,
    AccountsSettings settings)
{
    public const string Path = "/account";
    public const string Url = AccountsApp.PathBase + Path;
    public const string SignOutPath = "/sign-out";

    public static void Map(IEndpointRouteBuilder accounts)
    {
        accounts.MapGet(Path, (HttpContext http, AccountPage page, CancellationToken ct) => page.ShowAsync(http, ct));
        accounts.MapPost(Path + "/sessions/{id}/revoke",
            (string id, HttpContext http, AccountPage page, CancellationToken ct) => page.RevokeSessionAsync(http, id, ct));
        accounts.MapPost(Path + "/passkeys/{id}/revoke",
            (string id, HttpContext http, AccountPage page, CancellationToken ct) => page.RevokePasskeyAsync(http, id, ct));
        accounts.MapPost(Path + "/telegram", (HttpContext http, AccountPage page, CancellationToken ct) => page.TelegramCodeAsync(http, ct));
        accounts.MapPost(Path + "/profile", (HttpContext http, AccountPage page, CancellationToken ct) => page.SetProfileAsync(http, ct));
        accounts.MapPost(SignOutPath, (HttpContext http, AccountPage page, CancellationToken ct) => page.SignOutAsync(http, ct));
    }

    // Where the app that opened this page said to go back to, when that is one of the deployment's;
    // every form, error page and redirect carries it on, so a save does not lose the way back.
    private string? ReturnUrl(HttpContext http) => ReturnUrls.Allowed(settings, http.Request.Query["returnUrl"]);

    // The page, still leading back where it was opened from.
    public static string UrlBackTo(string? returnUrl) => Url + QueryBackTo(returnUrl);

    private static string QueryBackTo(string? returnUrl) =>
        returnUrl is null ? "" : $"?returnUrl={Uri.EscapeDataString(returnUrl)}";

    private string Here(HttpContext http) => UrlBackTo(ReturnUrl(http));

    // Back: to the app, or to the front of whichever host this page is on — the chat's, Sugary's, the
    // dashboard's — rather than one of them for all.
    private string Back(HttpContext http) => ReturnUrl(http) ?? "/";

    private async Task<IResult> ShowAsync(HttpContext http, CancellationToken ct)
    {
        var (viewer, refusal) = await guard.CheckAsync(http, Here(http), ct);
        return viewer is null ? refusal! : await RenderAsync(http, viewer, ct);
    }

    private async Task<IResult> RevokeSessionAsync(HttpContext http, string sessionId, CancellationToken ct)
    {
        var (viewer, refusal) = await guard.CheckAsync(http, Here(http), ct);
        if (viewer is null)
        {
            return refusal!;
        }

        if (!await sessions.RevokeAsync(viewer.UserId, sessionId, ct))
        {
            return NotFound(http);
        }

        await endings.TellAsync(viewer.TenantId, viewer.UserId, ct);
        return sessionId == viewer.SessionId ? SignedOut(http) : AccountsPages.SeeOther(http, Here(http));
    }

    // This device's own session, ended: it stays ended whatever the household's standing, so a
    // suspended household's person can still sign a shared device out.
    private async Task<IResult> SignOutAsync(HttpContext http, CancellationToken ct)
    {
        var (viewer, refusal) = await guard.CheckAsync(http, Here(http), ct, refuseSuspended: false);
        if (viewer is null)
        {
            // No session left to end is signed out already; a stale form is told so, and nothing ends.
            return refusal is Microsoft.AspNetCore.Http.HttpResults.RedirectHttpResult ? SignedOut(http) : refusal!;
        }

        await sessions.RevokeAsync(viewer.UserId, viewer.SessionId, ct);
        await endings.TellAsync(viewer.TenantId, viewer.UserId, ct);
        return SignedOut(http);
    }

    // Off to sign-in, which says they signed out and waits to be asked, and then back to the app.
    private IResult SignedOut(HttpContext http)
    {
        SessionCookie.Clear(http.Response, settings);
        return AccountsPages.SeeOther(http, SignInPage.Url(settings, ReturnUrl(http), signedOut: true));
    }

    private async Task<IResult> RevokePasskeyAsync(HttpContext http, string passkeyId, CancellationToken ct)
    {
        var (viewer, refusal) = await guard.CheckAsync(http, Here(http), ct);
        if (viewer is null)
        {
            return refusal!;
        }

        // The passkey this device signed in with takes this device's session with it: signed out, said so.
        var signedThisDeviceIn = (await sessions.ListAsync(viewer.UserId, ct))
            .Any(d => d.Id == viewer.SessionId && d.PasskeyId == passkeyId);
        var revocation = await passkeys.RevokeOwnAsync(viewer.UserId, passkeyId, ct);
        if (revocation == OwnRevocation.Revoked)
        {
            await endings.TellAsync(viewer.TenantId, viewer.UserId, ct);
        }

        return revocation switch
        {
            OwnRevocation.Revoked => signedThisDeviceIn ? SignedOut(http) : AccountsPages.SeeOther(http, Here(http)),
            OwnRevocation.Last => AccountsPages.Page(http, "Not revoked",
                $"""
                 <main class="card">
                   <h1>That passkey was not revoked</h1>
                   <p>{AccountPageView.LastPasskey}</p>
                   <a class="button primary" href="{AccountsPages.Encode(Here(http))}">Back to your account</a>
                 </main>
                 """, StatusCodes.Status409Conflict),
            _ => NotFound(http)
        };
    }

    // Whoever asks who is signed in (/accounts/me) and the chat hub's next connection read the
    // account's own row, so what is saved here is what they show.
    private async Task<IResult> SetProfileAsync(HttpContext http, CancellationToken ct)
    {
        var (viewer, refusal) = await guard.CheckAsync(http, Here(http), ct);
        if (viewer is null)
        {
            return refusal!;
        }

        var form = await http.Request.ReadFormAsync(ct);
        var (profile, problem) = Profile.Read(form["displayName"], form["avatarUrl"]);
        if (profile is null)
        {
            return await RenderAsync(http, viewer, ct,
                refused: new RefusedProfile(form["displayName"].ToString(), form["avatarUrl"].ToString(), problem!));
        }

        await people.SetProfileAsync(viewer.UserId, profile, ct);
        return AccountsPages.SeeOther(http, Here(http) + "#saved");
    }

    // Minted when asked for rather than whenever the page is shown: only its hash is kept, so it
    // can be shown once, and a page view that wrote a link each time would fill the store.
    private async Task<IResult> TelegramCodeAsync(HttpContext http, CancellationToken ct)
    {
        var (viewer, refusal) = await guard.CheckAsync(http, Here(http), ct);
        if (viewer is null)
        {
            return refusal!;
        }

        var code = await links.MintTelegramCodeAsync(viewer.TenantId, viewer.UserId, ct);
        return await RenderAsync(http, viewer, ct, code);
    }

    private async Task<IResult> RenderAsync(
        HttpContext http, SessionIdentity viewer, CancellationToken ct, TelegramCode? code = null, RefusedProfile? refused = null)
    {
        var household = await members.ListAsync(viewer.TenantId, ct);
        var configured = await configuration.HouseholdAsync(viewer.TenantId, ct);
        var named = (await configuration.ReadAsync(viewer.TenantId, HouseholdSections.SettingsSchema, ct))?.Name;
        var view = new AccountPageView
        {
            Me = household.Single(m => m.Id == viewer.UserId),
            AvatarUrl = viewer.AvatarUrl,
            Household = named ?? configured?.Name ?? "the household",
            Passkeys = await passkeys.ListAsync(viewer.UserId, ct),
            Devices = await sessions.ListAsync(viewer.UserId, ct),
            ThisSession = viewer.SessionId,
            TelegramLinked = await telegram.IsLinkedAsync(viewer.UserId, ct),
            Mailboxes = mailboxes.IsOffered ? await mailboxes.OfPersonAsync(viewer.UserId, ct) : null,
            // The home's voice server is the deployment's own; any other household's is one it set up.
            HasVoice = configured is { IsHome: true }
                       || (await tunnels.SetUpServersAsync(viewer.TenantId, ct)).Contains(HouseholdServerNames.Voice),
            SeesAll = [.. household.Where(m => m.SeesAllConversations && !m.Disabled).Select(m => m.DisplayName)],
            ReadsSugaryLogs = [.. household.Where(m => m.ReadsSugaryLogs && !m.Disabled).Select(m => m.DisplayName)],
            Back = Back(http),
            Query = QueryBackTo(ReturnUrl(http)),
            FormField = guard.FormField(http),
            RequestToken = guard.RequestToken(http),
            Zone = await zones.ZoneAsync(viewer.TenantId, ct),
            Now = clock.Time.GetUtcNow(),
            Code = code,
            CodeLink = code is null ? null : settings.Telegram.DeepLink(code.Code),
            Refused = refused
        };
        return AccountsPages.PersonsPage(http, "Your account", view.Render(),
            refused is null ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
    }

    private IResult NotFound(HttpContext http) =>
        AccountsPages.Page(http, "Not found",
            $"""
             <main class="card">
               <h1>That is not yours to revoke, or it is gone already</h1>
               <a class="button primary" href="{AccountsPages.Encode(Here(http))}">Back to your account</a>
             </main>
             """,
            StatusCodes.Status404NotFound);
}