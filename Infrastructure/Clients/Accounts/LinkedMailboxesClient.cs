using System.Net;
using Domain.Contracts;
using Domain.DTOs.Mail;
using Microsoft.Extensions.DependencyInjection;

namespace Infrastructure.Clients.Accounts;

// The mailboxes people linked, asked with the mail server's own credential. Nothing answered is kept here: what is lent
// has a lifetime its borrower goes by.
public sealed class LinkedMailboxesClient(HttpClient http, string credential) : ILinkedMailboxes
{
    public const string ClientName = "accounts-mailboxes";

    private readonly AccountsWire _accounts = new(http, credential);

    public async Task<IReadOnlyList<LinkedMailbox>> AllAsync(CancellationToken ct)
    {
        using var response = await _accounts.PostAsync(MailboxProtocol.Linked, new { }, ct);
        return (await AccountsWire.ReadAsync<LinkedMailboxes>(response, ct)).Mailboxes;
    }

    public async Task<MailboxAccess> AccessAsync(MailboxAccessQuery query, CancellationToken ct)
    {
        using var response = await _accounts.PostAsync(MailboxProtocol.Access, query, ct);
        return response.StatusCode == HttpStatusCode.NotFound
            ? throw new MailboxRefusedException((await AccountsWire.BodyAsync<MailboxRefused>(response, ct)).Reason)
            : await AccountsWire.ReadAsync<MailboxAccess>(response, ct);
    }
}

public static class LinkedMailboxesRegistration
{
    // The accounts service may be asking the provider for a fresh token meanwhile, so it is given longer than a lookup is.
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    public static IServiceCollection AddLinkedMailboxes(
        this IServiceCollection services, AccountsClientConfig config, string credential)
    {
        services.AddHttpClient(LinkedMailboxesClient.ClientName, http =>
        {
            http.BaseAddress = new Uri(config.BaseUrl.TrimEnd('/') + "/");
            http.Timeout = _timeout;
        });
        return services.AddSingleton<ILinkedMailboxes>(sp => new LinkedMailboxesClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(LinkedMailboxesClient.ClientName), credential));
    }
}