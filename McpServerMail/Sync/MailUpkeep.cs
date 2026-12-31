using System.Collections.Concurrent;
using System.Threading.Channels;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Exceptions;
using McpServerMail.Settings;
using McpServerMail.Store;
using Microsoft.Extensions.Logging;

namespace McpServerMail.Sync;

// Keeps the index as the mailboxes are linked, and copies each new one: a page at a time, newest first across all its
// folders, so it can be used meanwhile and goes on where it stopped after a restart.
//
// A log line here names a mailbox by its link and counts, and nothing a person or a sender wrote.
public sealed class MailUpkeep(
    ILinkedMailboxes accounts, IMailProviders providers, MailIndexWriter index, UpkeepSettings settings, TimeProvider clock,
    ILogger<MailUpkeep> logger) : IMailUpkeep, IDisposable
{
    private readonly SemaphoreSlim _listing = new(1, 1);
    private readonly SemaphoreSlim _copies = new(settings.CopiesAtOnce, settings.CopiesAtOnce);
    private readonly Channel<bool> _wanted =
        Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<string, bool> _copying = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _notBefore = new(StringComparer.Ordinal);
    private DateTimeOffset _listedAt = DateTimeOffset.MinValue;

    public async Task FreshenAsync(Account owner, CancellationToken ct)
    {
        await ListAsync(settings.LinkedAge, ct);
        var begun = (await index.MailboxesAsync(ct))
            .Where(mailbox => mailbox.TenantId == owner.TenantId && mailbox.UserId == owner.UserId)
            .Where(mailbox => mailbox.FoldersAt is null && MayBeAsked(mailbox))
            .Select(BeginAsync)
            .ToList();
        if (begun.Count == 0)
        {
            return;
        }

        try
        {
            // The work goes on for whoever asks next, however long this question may wait for it.
            await Task.WhenAll(begun).WaitAsync(settings.FirstAnswer, clock, ct);
        }
        catch (TimeoutException)
        {
        }

        _wanted.Writer.TryWrite(true);
    }

    // Everything linked anywhere gone over: the list, then every first copy to its end, but one already on its way.
    public async Task PassAsync(CancellationToken ct)
    {
        await ListAsync(TimeSpan.Zero, ct);
        await Task.WhenAll((await index.MailboxesAsync(ct)).Where(MayBeAsked).Select(mailbox => CopyAsync(mailbox, ct)));
    }

    // Until somebody asked about a mailbox nothing was known of, or the time is up.
    public async Task WantedAsync(CancellationToken ct)
    {
        using var due = new CancellationTokenSource(settings.Every, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(due.Token, ct);
        try
        {
            await _wanted.Reader.ReadAsync(either.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
    }

    public void Dispose()
    {
        _listing.Dispose();
        _copies.Dispose();
    }

    private async Task ListAsync(TimeSpan age, CancellationToken ct)
    {
        await _listing.WaitAsync(ct);
        try
        {
            if (clock.GetUtcNow() - _listedAt <= age)
            {
                return;
            }

            await index.KeepLinkedAsync(await accounts.AllAsync(ct), ct);
            _listedAt = clock.GetUtcNow();
        }
        catch (AccountsUnavailableException ex)
        {
            logger.LogWarning("The linked mailboxes could not be listed, so those known stand: {Reason}", ex.Message);
        }
        finally
        {
            _listing.Release();
        }
    }

    // Its folders and the first page of the first, which is what a person asking just after linking it is answered from.
    private async Task BeginAsync(Mailbox mailbox)
    {
        await GuardedAsync(mailbox, async () =>
        {
            if (await StepAsync(mailbox, CancellationToken.None))
            {
                await StepAsync(mailbox, CancellationToken.None);
            }
        });
    }

    private async Task CopyAsync(Mailbox mailbox, CancellationToken ct)
    {
        if (!_copying.TryAdd(mailbox.LinkId, true))
        {
            return;
        }

        try
        {
            await _copies.WaitAsync(ct);
            try
            {
                await GuardedAsync(mailbox, async () =>
                {
                    while (await StepAsync(mailbox, ct))
                    {
                    }
                });
            }
            finally
            {
                _copies.Release();
            }
        }
        finally
        {
            _copying.TryRemove(mailbox.LinkId, out _);
        }
    }

    // One question to the provider, and its answer kept. False once nothing is left to copy.
    private async Task<bool> StepAsync(Mailbox known, CancellationToken ct)
    {
        var turn = _turns.GetOrAdd(known.LinkId, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            // Unlinked meanwhile, there is nothing to keep an answer in.
            if ((await index.MailboxesAsync(ct)).FirstOrDefault(m => m.Id == known.Id) is not { } mailbox)
            {
                return false;
            }

            var provider = providers.Open(LinkOf(mailbox));
            if (mailbox.FoldersAt is null)
            {
                await index.KeepFoldersAsync(mailbox, await provider.FoldersAsync(ct), ct);
                return true;
            }

            if (await index.NextToCopyAsync(mailbox, ct) is not { } folder)
            {
                return false;
            }

            try
            {
                await index.KeepAsync(folder, mailbox, await provider.ChangesAsync(folder.ProviderId, folder.Cursor, ct), ct);
            }
            catch (MailCursorLostException)
            {
                await index.CopyAgainAsync(folder, mailbox, ct);
            }
            catch (MailFolderGoneException)
            {
                var folders = await provider.FoldersAsync(ct);
                await index.KeepFoldersAsync(mailbox, folders, ct);
                if (folders.Any(f => f.Id == folder.ProviderId))
                {
                    throw new MailUnavailableException("a folder is listed and cannot be opened");
                }
            }

            return true;
        }
        finally
        {
            turn.Release();
        }
    }

    // What a provider answers amiss ends this go at the mailbox and no other's; the next pass goes on from where it stopped.
    private async Task GuardedAsync(Mailbox mailbox, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (MailUnavailableException ex)
        {
            if (ex.RetryAfter is { } wait)
            {
                _notBefore[mailbox.LinkId] = clock.GetUtcNow() + wait;
            }

            logger.LogWarning("Mailbox {Mailbox} could not be read, and is tried again: {Reason}", mailbox.LinkId, ex.Message);
        }
        catch (Exception ex) when (ex is MailboxRefusedException or AccountsUnavailableException)
        {
            logger.LogWarning("Mailbox {Mailbox} could not be opened: {Reason}", mailbox.LinkId, ex.Message);
        }
    }

    private bool MayBeAsked(Mailbox mailbox) =>
        mailbox is { Ended: false, Stopped: false }
        && clock.GetUtcNow() >= _notBefore.GetValueOrDefault(mailbox.LinkId, DateTimeOffset.MinValue);

    private static LinkedMailbox LinkOf(Mailbox mailbox) =>
        new(mailbox.LinkId, mailbox.TenantId, mailbox.UserId, mailbox.Provider, mailbox.Address, mailbox.Ended, mailbox.Stopped);
}