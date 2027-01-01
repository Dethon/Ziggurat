using Accounts.Configuration;
using Accounts.Mailboxes;
using Domain.DTOs.Mail;

namespace Accounts.Internal;

// The mail server's way into the mailboxes people linked (MailboxProtocol), answered to it alone.
public static class MailboxesApi
{
    private const string Path = "/mailboxes";

    public static void Map(IEndpointRouteBuilder internalRoutes)
    {
        var routes = internalRoutes.MapGroup(Path).AddEndpointFilter(async (context, next) =>
            InternalCallers.MayAskAbout(context.HttpContext, InternalCallers.Mailboxes) ? await next(context) : InternalCallers.NotYours);

        routes.MapPost("/linked", async (HttpContext _, MailboxSignIns mailboxes, CancellationToken ct) =>
            Results.Ok(new LinkedMailboxes(await mailboxes.AllAsync(ct))));

        routes.MapPost("/access", async (
            HttpContext _, MailboxAccessQuery query, MailboxSignIns mailboxes, ILogger<MailboxSignIns> logger, CancellationToken ct) =>
        {
            try
            {
                return await mailboxes.AccessAsync(query, ct) switch
                {
                    ({ } access, _) => Results.Ok(access),
                    var (_, refusal) => Results.NotFound(new MailboxRefused(refusal ?? MailboxRefusal.NotLinked))
                };
            }
            catch (Exception ex) when (ex is MailboxUnavailableException or HouseholdSecretsUnavailableException)
            {
                logger.LogWarning("Mailbox {Mailbox} could not be opened: {Reason}", query.MailboxId, ex.Message);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });
    }
}