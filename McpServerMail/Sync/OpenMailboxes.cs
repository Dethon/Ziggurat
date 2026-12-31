using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Mail;
using McpServerMail.Outlook;
using McpServerMail.Settings;

namespace McpServerMail.Sync;

// Each mailbox opened once, so the token lent for it is used until it ends, and what Outlook asked of one caller (to wait,
// to ask less at once) holds for all.
public sealed class OpenMailboxes(IHttpClientFactory http, ILinkedMailboxes accounts, OutlookSettings outlook, TimeProvider clock)
    : IMailProviders
{
    public const string OutlookClient = "outlook-graph";

    private readonly ConcurrentDictionary<string, IMailProvider> _open = new(StringComparer.Ordinal);

    public IMailProvider Open(LinkedMailbox mailbox) => _open.GetOrAdd(mailbox.Id, _ => mailbox.Provider switch
    {
        MailProviders.Outlook => new OutlookMailbox(
            new GraphCalls(http.CreateClient(OutlookClient), mailbox, accounts, outlook, clock), outlook),
        _ => throw new MailUnavailableException($"this server reads no mailbox of the provider '{mailbox.Provider}'")
    });
}