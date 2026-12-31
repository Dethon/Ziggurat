using System.Security.Cryptography;
using System.Text;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Tools.Mail;
using Domain.Tools.Mail.Drafting;
using Domain.Tools.Mail.Reading;
using McpServerMail.Store;
using Microsoft.AspNetCore.StaticFiles;

namespace McpServerMail.Sync;

// Writes drafts where their person keeps their mail. What is kept here of what one says is a digest: while the draft still
// has it nobody else changed it, and only then is it written over, as the very version that was looked at.
public sealed class MailDrafting(
    IMailProviders providers, MailUpkeep upkeep, MailIndexWriter index, MailDraftStore drafts, IDraftHtml html, IMailHtml read,
    TimeProvider clock) : IMailDrafts
{
    private static readonly FileExtensionContentTypeProvider _mediaTypes = new();

    public long MostFileBytes(Account owner, IndexedMailbox mailbox) => ProviderOf(owner, mailbox).MostFileBytes;

    public Task<IReadOnlyList<KeptDraft>> AllAsync(Account owner, string mailboxId, CancellationToken ct) =>
        drafts.AllAsync(owner, mailboxId, ct);

    public async Task<WrittenDraft> ReadAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, CancellationToken ct) =>
        await ProviderOf(owner, mailbox).DraftAsync(draft.It.ProviderId, ct) is { Draft: { } now } ? Told(draft, now) : new WrittenDraft(DraftEnd.Gone);

    public async Task<WrittenDraft> BeginAsync(
        Account owner, IndexedMailbox mailbox, string name, DraftFile what, IndexedMessage? answered, CancellationToken ct)
    {
        var written = new WrittenDraft(DraftEnd.Gone);
        await upkeep.InTurnAsync(owner, mailbox.Id, async (kept, provider) =>
        {
            var begun = answered is null
                ? await provider.MakeDraftAsync(PartsOf(what, answers: null, before: null, html.Begin(what.Text, "")), ct)
                : await provider.AnswerAsync(answered.ProviderId, what.ToAll, ct);
            if (begun.Draft is not { } draft || await index.KeepAsync(kept, draft.FolderId, draft.Envelope, ct) is not { } number)
            {
                written = new WrittenDraft(begun.End == DraftEnd.Done ? DraftEnd.Gone : begun.End);
                return;
            }

            // Known by its name before anything else is asked: a reply is there from now on, whatever becomes of its text.
            await drafts.BeginAsync(kept, number, name, answered?.Number, DigestOf(draft, new DraftParts()), ct);
            var known = (await drafts.AllAsync(owner, mailbox.Id, ct)).First(one => one.It.Number == number);
            written = answered is null ? Told(known, draft) : await WriteAsync(kept, provider, known, draft, what, ct);
        }, ct);
        return written;
    }

    public async Task<WrittenDraft> WriteAsync(
        Account owner, IndexedMailbox mailbox, KeptDraft draft, DraftFile what, WrittenDraft? asRead, CancellationToken ct)
    {
        var written = new WrittenDraft(DraftEnd.Gone);
        await upkeep.InTurnAsync(owner, mailbox.Id, async (kept, provider) =>
        {
            var now = (await provider.DraftAsync(draft.It.ProviderId, ct)).Draft;
            // As it is known in this turn: somebody else here may have written it since it was found.
            var known = (await drafts.AllAsync(owner, mailbox.Id, ct)).FirstOrDefault(one => one.It.Number == draft.It.Number);
            written = now is null || known is null ? new WrittenDraft(DraftEnd.Gone)
                : asRead is not null && asRead.Version != now.Version || Told(known, now).IsTheirs ? Told(known, now) with { End = DraftEnd.Changed }
                : await WriteAsync(kept, provider, known, now, what, ct);
        }, ct);
        return written;
    }

    public async Task<DraftEnd> AttachAsync(
        Account owner, IndexedMailbox mailbox, KeptDraft draft, string name, byte[] bytes, AttachedFile? instead, CancellationToken ct)
    {
        var provider = ProviderOf(owner, mailbox);
        // What was sent meanwhile would take a file too, and its person's copy would no longer be what they sent.
        if (await provider.DraftAsync(draft.It.ProviderId, ct) is { End: not DraftEnd.Done } no)
        {
            return no.End;
        }

        var type = _mediaTypes.TryGetContentType(name, out var known) ? known : "application/octet-stream";
        // Its person sees two for a moment, and never none.
        var end = await provider.AttachAsync(draft.It.ProviderId, new DraftAttachment(name, type, bytes), ct);
        return end != DraftEnd.Done ? end
            : instead is null ? await ToldOfFilesAsync(owner, mailbox, draft, ct)
            : await DetachAsync(owner, mailbox, draft, instead, ct);
    }

    public async Task<DraftEnd> DetachAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, AttachedFile file, CancellationToken ct)
    {
        var provider = ProviderOf(owner, mailbox);
        var end = (await provider.DraftAsync(draft.It.ProviderId, ct)).End is var drafted and not DraftEnd.Done
            ? drafted
            : await provider.DetachAsync(draft.It.ProviderId, file.It.Id, ct);
        return end == DraftEnd.Done ? await ToldOfFilesAsync(owner, mailbox, draft, ct) : end;
    }

    public Task<DraftToSend?> ToSendAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, CancellationToken ct) =>
        ToSendAsync(ProviderOf(owner, mailbox), draft, ct);

    public async Task<DraftSending> SendAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, string seal, CancellationToken ct)
    {
        var sending = new DraftSending(DraftEnd.Gone);
        await upkeep.InTurnAsync(owner, mailbox.Id, async (kept, provider) =>
        {
            if (await ToSendAsync(provider, draft, ct) is not { } now)
            {
                return;
            }

            if (now.Seal != seal)
            {
                sending = new DraftSending(DraftEnd.Changed);
                return;
            }

            // Before it goes: were this server gone before it hears, the next question still says that it may have.
            await drafts.TriedAsync(kept, draft.It.Number, clock.GetUtcNow(), ct);
            sending = await SendOnceAsync(provider, draft.It.ProviderId);
            if (sending.End is DraftEnd.Done or DraftEnd.Gone)
            {
                await index.KeepAsync(kept, folderId: null, new MailEnvelope(draft.It.ProviderId) { IsDraft = false }, CancellationToken.None);
            }
            else if (sending.End is not DraftEnd.Unknown)
            {
                await drafts.TriedAsync(kept, draft.It.Number, at: null, CancellationToken.None);
            }
        }, ct);
        return sending;
    }

    private static async Task<DraftSending> SendOnceAsync(IMailProvider provider, string id)
    {
        try
        {
            return await provider.SendAsync(id, CancellationToken.None);
        }
        catch (MailUnavailableException)
        {
            return new DraftSending(await WentAsync(provider, id) ? DraftEnd.Done : DraftEnd.Unknown);
        }
    }

    // Asked about, never for again: what is a draft no more was sent. What is one still may be on its way.
    private static async Task<bool> WentAsync(IMailProvider provider, string id)
    {
        try
        {
            return (await provider.DraftAsync(id, CancellationToken.None)).End == DraftEnd.Gone;
        }
        catch (MailUnavailableException)
        {
            return false;
        }
    }

    private async Task<DraftToSend?> ToSendAsync(IMailProvider provider, KeptDraft draft, CancellationToken ct)
    {
        if ((await provider.DraftAsync(draft.It.ProviderId, ct)).Draft is not { } now
            || await provider.AttachmentsAsync(draft.It.ProviderId, ct) is not { } files)
        {
            return null;
        }

        var told = Told(draft, now);
        var said = files.OrderBy(file => file.Id, StringComparer.Ordinal).Select(file => $"{file.Id} {file.Size} {file.Name}")
            .Prepend(told.File!.Text).Prepend(DigestOf(now, new DraftParts())).Prepend(draft.It.ProviderId);
        // What its person changed is told whole, with what it quotes.
        return new DraftToSend(told.File, files, told.IsTheirs ? 0 : html.Read(now.Html).Rest.Length, Sealed(said));
    }

    private static string Sealed(IEnumerable<string> said) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', said))));

    private async Task<DraftEnd> ToldOfFilesAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, CancellationToken ct)
    {
        await upkeep.InTurnAsync(owner, mailbox.Id, async (kept, provider) =>
        {
            if (await provider.AttachmentsAsync(draft.It.ProviderId, ct) is { } files)
            {
                await index.KeepAsync(
                    kept, folderId: null, new MailEnvelope(draft.It.ProviderId) { HasAttachments = files.Any(file => !file.IsInline) }, ct);
            }
        }, ct);
        return DraftEnd.Done;
    }

    private async Task<WrittenDraft> WriteAsync(
        Mailbox mailbox, IMailProvider provider, KeptDraft draft, MailDraft now, DraftFile what, CancellationToken ct)
    {
        // A reply its provider began, and nobody wrote in yet, has no text of its own.
        var parts = PartsOf(what, draft.Answers, now,
            html.Read(now.Html).Own is null ? html.Begin(what.Text, now.Html) : html.Rewrite(now.Html, what.Text));
        // Were its answer lost on the way, the draft would say what nobody here is known to have written.
        await drafts.WroteAsync(mailbox, draft.It.Number, $"{draft.Written} {DigestOf(now, parts)}", ct);
        var answer = await provider.ChangeDraftAsync(draft.It.ProviderId, now.Version, parts, ct);
        if (answer.Draft is not { } written)
        {
            await drafts.WroteAsync(mailbox, draft.It.Number, draft.Written, ct);
            return new WrittenDraft(answer.End);
        }

        await index.KeepAsync(mailbox, written.FolderId, written.Envelope, ct);
        var digest = DigestOf(written, new DraftParts());
        await drafts.WroteAsync(mailbox, draft.It.Number, digest, ct);
        return Told(draft with { Written = digest }, written);
    }

    // What its person changed is told as any message is, since it may be anybody's words by now.
    private WrittenDraft Told(KeptDraft draft, MailDraft now)
    {
        var text = html.Read(now.Html);
        var isTheirs = !draft.Written.Split(' ').Contains(DigestOf(now, new DraftParts()));
        return new WrittenDraft(DraftEnd.Done, new DraftFile
        {
            To = now.Envelope.To,
            Cc = now.Envelope.Cc,
            Bcc = now.Bcc,
            Subject = MessageText.Line(now.Envelope.Subject ?? ""),
            Answers = draft.Answers,
            Text = isTheirs
                ? MessageText.Of(new MailBody(now.Envelope.Id, now.Html, IsHtml: true, ""), now.Envelope.Subject ?? "", read).Text
                : text.Own ?? ""
        })
        { Version = now.Version, IsTheirs = isTheirs };
    }

    // In an answer, whom it goes to and its subject are as its provider began it where they are left out. With `to` said, all
    // three are what is said.
    private static DraftParts PartsOf(DraftFile what, int? answers, MailDraft? before, string whole)
    {
        var asBegun = answers is not null && what.To is null;
        return new DraftParts
        {
            To = what.To ?? (asBegun ? null : []),
            Cc = what.Cc ?? (asBegun ? null : []),
            Bcc = what.Bcc ?? (asBegun ? null : []),
            // Read back with a code in it withheld, it is not to be written so.
            Subject = what.Subject is null ? answers is null ? "" : null
                : before is not null && what.Subject == MessageText.Line(before.Envelope.Subject ?? "") ? null
                : what.Subject,
            Html = whole
        };
    }

    // Of all a draft says, as it is once these parts are written: whom to by address alone, since a name may be filled in.
    private string DigestOf(MailDraft draft, DraftParts parts)
    {
        var text = html.Read(parts.Html ?? draft.Html);
        var said = new[]
        {
            people(parts.To ?? draft.Envelope.To), people(parts.Cc ?? draft.Envelope.Cc), people(parts.Bcc ?? draft.Bcc),
            (parts.Subject ?? draft.Envelope.Subject ?? "").Trim(), text.Own ?? "", text.Rest
        };
        return Sealed(said);

        static string people(IReadOnlyList<MailAddress>? some) =>
            string.Join(' ', (some ?? []).Select(one => one.Address.ToLowerInvariant()).Order(StringComparer.Ordinal));
    }

    private IMailProvider ProviderOf(Account owner, IndexedMailbox mailbox) =>
        providers.Open(new LinkedMailbox(mailbox.Id, owner.TenantId, owner.UserId, mailbox.Provider, mailbox.Address));
}