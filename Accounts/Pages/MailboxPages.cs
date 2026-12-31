using Accounts.Mailboxes;
using Accounts.Settings;

namespace Accounts.Pages;

// A person linking a mailbox, from the line on their account page: off to its provider, back with the provider's
// answer, and unlinking. The callback's address is registered with Microsoft, so it does not move.
public static class MailboxPages
{
    private const string Outlook = AccountPage.Path + "/mailboxes/outlook";
    private const string Callback = Outlook + "/callback";

    public const string StartUrl = AccountsApp.PathBase + Outlook + "/start";

    public static string UnlinkUrl(string mailboxId) => $"{AccountPage.Url}/mailboxes/{mailboxId}/unlink";

    public static void Map(IEndpointRouteBuilder accounts)
    {
        // A link and not a form: the pages' policy lets a form lead nowhere but here, and it changes nothing.
        accounts.MapGet(Outlook + "/start", async (
            HttpContext http, PageGuard guard, MailboxSignIns mailboxes, AccountsSettings settings, CancellationToken ct) =>
        {
            var back = ReturnUrls.Allowed(settings, http.Request.Query["returnUrl"]);
            var (viewer, refusal) = await guard.CheckAsync(http, AccountPage.UrlBackTo(back), ct);
            if (viewer is null)
            {
                return refusal!;
            }

            return mailboxes.IsOffered
                ? await SaidAsync(http, () => Task.FromResult(
                    Results.Redirect(mailboxes.Start(viewer.UserId, CallbackUrl(settings), back))))
                : Results.NotFound();
        });

        accounts.MapGet(Callback, async (
            HttpContext http, PageGuard guard, MailboxSignIns mailboxes, CancellationToken ct) =>
        {
            var (viewer, refusal) = await guard.CheckAsync(http, AccountPage.Url, ct);
            return viewer is null
                ? refusal!
                : await SaidAsync(http, async () => AccountsPages.SeeOther(http, AccountPage.UrlBackTo(
                    await mailboxes.FinishAsync(
                        viewer.TenantId, viewer.UserId, http.Request.Query["state"], http.Request.Query["code"])) + "#mailboxes"));
        });

        accounts.MapPost(AccountPage.Path + "/mailboxes/{id}/unlink", async (
            string id, HttpContext http, PageGuard guard, MailboxSignIns mailboxes, AccountsSettings settings, CancellationToken ct) =>
        {
            var here = AccountPage.UrlBackTo(ReturnUrls.Allowed(settings, http.Request.Query["returnUrl"]));
            var (viewer, refusal) = await guard.CheckAsync(http, here, ct);
            if (viewer is null)
            {
                return refusal!;
            }

            return await mailboxes.UnlinkAsync(viewer.UserId, id, ct)
                ? AccountsPages.SeeOther(http, here + "#mailboxes")
                : Notice(http, "That mailbox is not yours to unlink, or it is gone already", "", here, StatusCodes.Status404NotFound);
        });
    }

    // On the main host whichever one the account page is open on: Microsoft sends people back to the one address
    // registered with it, and the session is good on both.
    private static string CallbackUrl(AccountsSettings settings) =>
        new Uri(settings.PublicBase, AccountsApp.PathBase.TrimStart('/') + Callback).AbsoluteUri;

    private static async Task<IResult> SaidAsync(HttpContext http, Func<Task<IResult>> go)
    {
        try
        {
            return await go();
        }
        catch (MailboxNotLinkedException ex)
        {
            return Notice(http, "That mailbox was not linked", ex.Message, AccountPage.UrlBackTo(ex.ReturnUrl), StatusCodes.Status400BadRequest);
        }
    }

    private static IResult Notice(HttpContext http, string title, string why, string back, int status) =>
        AccountsPages.Page(http, title,
            $"""
             <main class="card">
               <h1>{title}</h1>
               <p>{AccountsPages.Encode(why)}</p>
               <a class="button primary" href="{AccountsPages.Encode(back)}">Back to your account</a>
             </main>
             """, status);
}