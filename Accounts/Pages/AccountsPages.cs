using System.Net;
using Accounts.Links;
using Accounts.Passkeys;
using Accounts.Sessions;

namespace Accounts.Pages;

// The service's own pages: a link's enrollment and sign-in here, a person's account and the
// household's members in their own classes. Server-rendered, with one small script for
// navigator.credentials, so they need nothing of the apps they let people into.
public static class AccountsPages
{
    public const string ScriptPath = "/passkeys.js";
    public const string ThemeScriptPath = "/theme.js";
    public const string SignedOutScriptPath = "/signed-out.js";

    // The scripts and type are this service's own, and nothing is asked of any other host: the enrollment page's
    // address carries its link's token. Forms post only back here.
    private const string Policy =
        "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'unsafe-inline'; font-src 'self'; "
        + "base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    // A person's own page draws their picture, which they may keep anywhere on the web.
    private const string PolicyWithPicture = Policy + "; img-src 'self' https:";

    public static void Map(IEndpointRouteBuilder accounts)
    {
        accounts.MapGet(LinkStore.EnrollPath + "/{token}", async (
            string token, HttpContext http, LinkStore links, SessionStore sessions, CancellationToken ct) =>
        {
            // Most often the link worked already and whoever opened it again holds a passkey, so the way on
            // is signing in — a button, since an installed app has nothing else to leave the page by.
            if (await links.FindOpenAsync(token, ct) is not { } link)
            {
                return Page(http, PasskeyEndpoints.RefusedLink,
                    $"""
                     <main class="card">
                       {Mark(Icons.Link)}
                       <h1>{PasskeyEndpoints.RefusedLink}</h1>
                       <p>It has been used already, a newer one was made, its week is up, or whoever made it no longer
                       manages the household.</p>
                       <p>If you made a passkey with it, you are all set: sign in with that passkey. If not, ask an owner
                       of your household for a new link.</p>
                       <a class="button primary" href="{AccountsApp.PathBase}{SignInPage.Path}">Sign in</a>
                     </main>
                     """,
                    StatusCodes.Status410Gone);
            }

            if (link.Waits)
            {
                return Page(http, "Household suspended",
                    $"""
                     <main class="card">
                       {Mark(Icons.Pause)}
                       <h1>Household suspended</h1>
                       <p>{PasskeyEndpoints.WaitingLink}</p>
                     </main>
                     """,
                    StatusCodes.Status403Forbidden);
            }

            // A link opened where somebody else is signed in — an owner trying the link they meant to send,
            // a link sent to the wrong person — would sign this device in as the link's person without a
            // word: Hugo opened Sara's and was Sara afterwards.
            var cookie = http.Request.Cookies[SessionCookie.Name];
            var signedIn = string.IsNullOrEmpty(cookie) ? null : await sessions.VerifyAsync(cookie, ct);
            var somebodyElse = signedIn is not null && signedIn.UserId != link.UserId
                ? $"""
                   <p class="notice warning" role="alert">This device is signed in as <strong>{Encode(signedIn.DisplayName)}</strong>.
                   Creating a passkey here signs it in as {Encode(link.DisplayName)} instead: if this link is not yours,
                   close this page and tell whoever sent it.</p>
                   """
                : "";
            return Page(http, "Add a passkey",
                $"""
                 <main class="card" data-passkey="enroll" data-token="{Encode(token)}">
                   {Mark(Icons.Key)}
                   <h1>Add a passkey</h1>
                   <p class="lead">For <strong>{Encode(link.DisplayName)}</strong>.</p>
                   {somebodyElse}
                   <p>A passkey is how you sign in here: this device keeps it, and signing in is unlocking it the way
                   you unlock the device — a fingerprint, your face or the screen lock. No password, nothing to type.</p>
                   <button type="button" class="primary" id="go">Create a passkey</button>
                   <p id="status" class="status" role="status"></p>
                 </main>
                 """);
        });

        accounts.MapGet(SignInPage.Path, (string? returnUrl, string? signedOut, HttpContext http) =>
        {
            var justSignedOut = signedOut == "1";
            return Page(http, "Sign in",
                $"""
                 <main class="card" data-passkey="sign-in" data-return-url="{Encode(returnUrl ?? "")}"{(justSignedOut ? "" : " data-autostart")}>
                   {Mark(Icons.Key)}
                   {(justSignedOut ? "<p class=\"notice\" role=\"status\">You signed out of this device.</p>" : "")}
                   <h1>Sign in</h1>
                   <p class="lead">With the passkey you made for this household. Nothing to type: unlock it the way you
                   unlock this device.</p>
                   <button type="button" class="primary" id="go">Sign in with a passkey</button>
                   <p id="status" class="status" role="status"></p>
                   <details class="help">
                     <summary>No passkey on this device?</summary>
                     <p>If your phone holds one, choose <em>another device</em> when the passkey prompt opens and follow
                     what your phone shows.</p>
                     <p>If you have none anywhere — a new phone, a passkey you revoked — ask an owner of your household
                     for a recovery link, and open it on this device.</p>
                   </details>
                 </main>
                 <script src="{AccountsApp.PathBase}{SignedOutScriptPath}"></script>
                 """);
        });

        accounts.MapGet(ScriptPath, () => Results.Text(PasskeyScript.Source, "text/javascript"));
        accounts.MapGet(ThemeScriptPath, () => Results.Text(ThemeScript, "text/javascript"));
        accounts.MapGet(SignedOutScriptPath, () => Results.Text(SignedOutScript, "text/javascript"));
        PageFonts.Map(accounts);
    }

    internal static string Encode(string text) => WebUtility.HtmlEncode(text);

    // After a form has changed something, the browser goes back to the page by a GET, so reloading
    // it does not post the form again.
    internal static IResult SeeOther(HttpContext http, string path)
    {
        http.Response.Headers.Location = path;
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }

    // A page's glyph, drawn inline: no picture is fetched for one.
    internal static string Mark(string glyph) =>
        $"""<div class="mark" aria-hidden="true"><svg viewBox="0 0 24 24" width="28" height="28" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">{glyph}</svg></div>""";

    internal static string Icon(string glyph, int size = 18, string cssClass = "") =>
        $"""<svg aria-hidden="true"{(cssClass.Length > 0 ? $" class=\"{cssClass}\"" : "")} viewBox="0 0 24 24" width="{size}" height="{size}" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">{glyph}</svg>""";

    internal static class Icons
    {
        public const string Key =
            """<path d="M2.586 17.414A2 2 0 0 0 2 18.828V21a1 1 0 0 0 1 1h3a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h1a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h.172a2 2 0 0 0 1.414-.586l.814-.814a6.5 6.5 0 1 0-4-4z"/><circle cx="16.5" cy="7.5" r=".5" fill="currentColor"/>""";

        public const string Link =
            """<path d="M9 17H7A5 5 0 0 1 7 7h2"/><path d="M15 7h2a5 5 0 1 1 0 10h-2"/><line x1="8" x2="16" y1="12" y2="12"/>""";

        public const string Back = """<path d="m15 18-6-6 6-6"/>""";

        public const string Opens = """<path d="m9 18 6-6-6-6"/>""";

        public const string Check = """<path d="M20 6 9 17l-5-5"/>""";

        public const string Copy =
            """<rect width="14" height="14" x="8" y="8" rx="2"/><path d="M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2"/>""";

        public const string SignOut =
            """<path d="M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4"/><polyline points="16 17 21 12 16 7"/><line x1="21" x2="9" y1="12" y2="12"/>""";

        public const string Pause = """<circle cx="12" cy="12" r="10"/><line x1="10" x2="10" y1="15" y2="9"/><line x1="14" x2="14" y1="15" y2="9"/>""";
    }

    // The theme the person chose in the chat, where these pages share its host and so its storage, set
    // before the body is drawn so the way in and out does not flash the other colours. Elsewhere, and
    // with storage refused, the system's choice stands.
    private const string ThemeScript =
        """
        (() => {
          try {
            const theme = localStorage.getItem('theme');
            if (theme === 'light' || theme === 'dark') {
              document.documentElement.setAttribute('data-theme', theme);
              document.querySelectorAll('meta[name="theme-color"]').forEach(meta => {
                meta.removeAttribute('media');
                meta.content = theme === 'dark' ? '#171310' : '#f3ede1';
              });
            }
          } catch {
            // No storage: the system's colours.
          }
        })();
        """;

    // The chat keeps what it last showed on the device, so it opens at once (its js/last-visit.js), and
    // that is one person's conversations. Whoever is at sign-in is signed out here — they signed out,
    // their session ended, or they are somebody else — so what the chat kept goes before anybody is let
    // in. Only where these pages share the chat's host; elsewhere there is no such database to delete.
    private const string SignedOutScript =
        """
        (() => {
          try {
            indexedDB.deleteDatabase('webchat-last-visit');
          } catch {
            // No storage: nothing was kept.
          }
        })();
        """;

    // A page that says one thing, or asks for one: a card in the middle of the screen.
    internal static IResult Page(HttpContext http, string title, string body, int status = StatusCodes.Status200OK) =>
        Document(http, title, "notice-page", body, Policy, status);

    // A person's own page, under a bar as the household's admin pages are.
    internal static IResult PersonsPage(HttpContext http, string title, string body, int status) =>
        Document(http, title, "persons-page", body, PolicyWithPicture, status);

    private static IResult Document(HttpContext http, string title, string kind, string body, string policy, int status)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentSecurityPolicy = policy;
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Content(
            $$"""
              <!doctype html>
              <html lang="en">
              <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
                <meta name="theme-color" content="#f3ede1" media="(prefers-color-scheme: light)">
                <meta name="theme-color" content="#171310" media="(prefers-color-scheme: dark)">
                <title>{{Encode(title)}} · Ziggurat</title>
                <script src="{{AccountsApp.PathBase}}{{ThemeScriptPath}}"></script>
                <style>{{PageStyle.Source}}</style>
              </head>
              <body class="{{kind}}">
              {{body}}
              <script src="{{AccountsApp.PathBase}}{{ScriptPath}}"></script>
              </body>
              </html>
              """,
            "text/html; charset=utf-8",
            statusCode: status);
    }
}