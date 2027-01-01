using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Exceptions;
using McpServerMail.Settings;
using McpServerMail.Store;
using Microsoft.Extensions.Logging;

namespace McpServerMail.Sync;

// Reads the contacts of a mailbox when they are asked about, all of them each time: they are few, and what their provider
// says of their changes is by the folder. A log line here names a mailbox by its link, as MailUpkeep's do.
public sealed class MailContactBook(
    MailUpkeep upkeep, IMailProviders providers, MailContactStore contacts, MailOperations operations, UpkeepSettings settings, TimeProvider clock,
    ILogger<MailContactBook> logger) : IMailContactBook
{
    // When a mailbox's could last not be read, so that a provider that is away is not asked at every question.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failedAt = new(StringComparer.Ordinal);

    public bool AreKept(Account owner, IndexedMailbox mailbox) => providers.Open(owner, mailbox).Contacts is not null;

    public async Task<KnownContacts> AllAsync(Account owner, IndexedMailbox mailbox, bool anew, CancellationToken ct)
    {
        var isNow = false;
        if (!mailbox.Ended && (anew || !_failedAt.TryGetValue(mailbox.Id, out var failed) || clock.IsPast(failed, settings.AskedAge)))
        {
            try
            {
                // The reading goes on for whoever asks next, however long this question may wait for it.
                isNow = await ReadAsync(owner, mailbox.Id, anew ? TimeSpan.Zero : settings.AskedAge, CancellationToken.None)
                    .WaitAsync(settings.AnswerWithin, clock, ct);
            }
            catch (TimeoutException)
            {
            }
        }

        var (all, readAt) = await contacts.AllAsync(owner, mailbox.Id, ct);
        return new KnownContacts(all, readAt, isNow);
    }

    // As they are from now on. False where they could not be read.
    public Task<bool> ReadAnewAsync(Account owner, string mailboxId, CancellationToken ct) => ReadAsync(owner, mailboxId, TimeSpan.Zero, ct);

    private async Task<bool> ReadAsync(Account owner, string mailboxId, TimeSpan age, CancellationToken ct)
    {
        try
        {
            var isThere = await upkeep.InTurnAsync(owner, mailboxId, async (mailbox, provider) =>
            {
                // Read by another question while this one waited its turn.
                if (!clock.IsPast(mailbox.ContactsReadAt, age))
                {
                    return;
                }

                var began = clock.GetUtcNow();
                await contacts.KeepAsync(mailbox, await provider.Contacts!.AllAsync(ct), began, ct);
                await operations.SettleContactsAsync(mailbox, began, ct);
            }, ct);
            _failedAt.TryRemove(mailboxId, out _);
            return isThere;
        }
        catch (Exception ex) when (ex is MailUnavailableException or MailboxRefusedException or NoMailboxException or AccountsUnavailableException)
        {
            _failedAt[mailboxId] = clock.GetUtcNow();
            logger.LogWarning("The contacts of mailbox {Mailbox} could not be read: {Reason}", mailboxId, ex.Message);
            return false;
        }
    }
}