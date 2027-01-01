using System.Text.RegularExpressions;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Contacts;
using Domain.Tools.Mail.Filing;
using Domain.Tools.Mail.Reading;
using Domain.Tools.Text;

namespace Domain.Tools.Mail.Vfs;

// The contacts of a mailbox, each a file. Written as it is asked for, and every change an operation that ./undo puts back.
public sealed partial class MailFileSystem
{
    private const string ContactsName = MailNames.ContactsName;
    private const int MostContactBytes = 64 * 1024;

    private static bool IsUnder(string path, string directory) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries) is [_, var second, ..] && second == directory;

    // Whether a statement names a table, so that what its rows are asked of is asked for it alone.
    private static bool Names(string sql, string table) =>
        Regex.IsMatch(sql, $@"\b{table}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Those of a mailbox by what they are called. Note: how old they are, where they are not as they are now.
    private async Task<FsResult<ContactsHere>> ContactsOfAsync(IndexedMailbox mailbox, bool anew, CancellationToken ct)
    {
        if (!contacts.AreKept(_reader!, mailbox))
        {
            return HasNoContacts<ContactsHere>(mailbox);
        }

        var known = await contacts.AllAsync(_reader!, mailbox, anew, ct);
        return known switch
        {
            { IsNow: true } => new FsResult<ContactsHere>.Ok(new ContactsHere(known.All, null)),
            _ when mailbox.Ended && (anew || known.ReadAt is null) => SignInEnded<ContactsHere>(mailbox),
            { ReadAt: { } readAt } when !anew => new FsResult<ContactsHere>.Ok(new ContactsHere(known.All,
                $"The contacts of {MountPoint}/{mailbox.Directory} could not be brought up to date just now, so they are as they were at "
                + $"{MailStanding.Written(readAt, await ZoneAsync(ct))}.")),
            _ => Fail<ContactsHere>(ToolError.Codes.TransientDependency,
                $"The contacts of {MountPoint}/{mailbox.Directory} could not be asked for just now{(anew ? ", so nothing was changed" : "")}.")
        };
    }

    private FsResult<T> HasNoContacts<T>(IndexedMailbox mailbox) where T : class => Fail<T>(ToolError.Codes.UnsupportedOperation,
        $"Whoever keeps {MountPoint}/{mailbox.Directory} has no contacts, so there are none to read or make.");

    private async Task<FsResult<MailNode>> ContactAtAsync(IndexedMailbox mailbox, string path, string name, CancellationToken ct) =>
        MailNames.ContactIn(name) is not { } number ? NotFound<MailNode>(path)
        : !(await ContactsOfAsync(mailbox, anew: false, ct)).TryGetValue(out var here, out var failed) ? new FsResult<MailNode>.Err(failed)
        : here.All.FirstOrDefault(contact => contact.Number == number) is { } it ? Found(new MailNode.Contact(mailbox, it))
        : NotFound<MailNode>(path);

    private static string PathOf(IndexedMailbox mailbox, IndexedContact contact) =>
        $"{mailbox.Directory}/{ContactsName}/{MailNames.ContactSegment(contact.Number, ContactParts.LabelOf(contact.It))}";

    private async Task<(IReadOnlyList<ContactRow> Rows, string? Note)> ContactRowsAsync(
        string sql, IReadOnlyList<IndexedMailbox> mailboxes, CancellationToken ct)
    {
        if (!Names(sql, MailTables.ContactsName))
        {
            return ([], null);
        }

        var asked = await Task.WhenAll(mailboxes.Select(async mailbox => (Of: mailbox, Here: await ContactsOfAsync(mailbox, anew: false, ct))));
        return (
            [
                .. asked.SelectMany(at => at.Here.TryGetValue(out var here, out _)
                    ? here.All.Select(contact => new ContactRow(at.Of.Directory, PathOf(at.Of, contact), contact))
                    : [])
            ],
            MailStanding.Joined([.. asked.Select(at => at.Here.TryGetValue(out var here, out var failed) ? here.Note : failed.Message)]));
    }

    // One written whole: another where its path has no key, and in place of the one its key names.
    private async Task<FsResult<Written>> WriteContactAsync(string path, string content, bool overwrite, CancellationToken ct)
    {
        if (!(await ContactSpotAsync(path, ct)).TryGetValue(out var spot, out var nowhere))
        {
            return new FsResult<Written>.Err(nowhere);
        }

        if (spot.It is { } standing && !overwrite)
        {
            return Fail<Written>(ToolError.Codes.AlreadyExists, $"{MountPoint}/{PathOf(spot.Of, standing)} is there already.",
                "Edit it, or write it whole with overwrite, which takes from it what is left out.");
        }

        return ContactFile.Parse(content).TryGetValue(out var contact, out var wrong)
            ? (await PutContactAsync(spot, contact, ct)).Map(note => new Written(note, spot.It is not null))
            : new FsResult<Written>.Err(wrong);
    }

    private async Task<FsResult<FsEditResult>> EditContactAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct)
    {
        if (!(await ContactSpotAsync(path, ct)).TryGetValue(out var spot, out var nowhere))
        {
            return new FsResult<FsEditResult>.Err(nowhere);
        }

        if (spot.It is not { } standing)
        {
            return NotFound<FsEditResult>(path);
        }

        if (!TextEdits.Apply(ContactFile.Write(standing.It), edits).TryGetValue(out var applied, out var unmatched))
        {
            return new FsResult<FsEditResult>.Err(unmatched);
        }

        return !ContactFile.Parse(applied.Text).TryGetValue(out var contact, out var wrong)
            ? new FsResult<FsEditResult>.Err(wrong)
            : (await PutContactAsync(spot, contact, ct)).Map(note => new FsEditResult
            {
                Status = "success", FilePath = path, TotalOccurrencesReplaced = applied.Total, Edits = applied.Details, Note = note
            });
    }

    private async Task<FsResult<FsRemoveResult>> RemoveContactAsync(string path, CancellationToken ct)
    {
        if (!(await ContactSpotAsync(path, ct)).TryGetValue(out var spot, out var nowhere))
        {
            return new FsResult<FsRemoveResult>.Err(nowhere);
        }

        return spot.It is not { } it
            ? NotFound<FsRemoveResult>(path)
            : (await ChangeContactAsync(spot, ContactParts.LabelOf(it.It), ContactFile.Write(it.It), null, ct)).Map(done => new FsRemoveResult
            {
                Status = "success", Message = "It is among the contacts no more.", OriginalPath = path, TrashPath = "", Note = UndoOf(spot.Of, done.Operation)
            });
    }

    private async Task<FsResult<string>> PutContactAsync(ContactSpot spot, MailContact what, CancellationToken ct)
    {
        // Left out, it is called as it was, or as its file is.
        var name = what.Of(ContactParts.Name) is [var given] ? given : spot.It is { } standing ? standing.It.Of(ContactParts.Name).FirstOrDefault() : spot.Name;
        var contact = what with
        {
            Parts = [.. name is null ? [] : new[] { new ContactPart(ContactParts.Name, [name]) }, .. what.Parts.Where(part => part.Name != ContactParts.Name)]
        };
        var (was, becomes) = (spot.It is { } before ? ContactFile.Write(before.It) : null, ContactFile.Write(contact));
        if (was == becomes)
        {
            return Invalid<string>($"'{ContactParts.LabelOf(contact)}' is so already: nothing would change.");
        }

        if (contact.Parts.Count == 0)
        {
            return Invalid<string>("There would be nothing left of it: to remove a contact, remove its file.");
        }

        if (!(await ChangeContactAsync(spot, ContactParts.LabelOf(contact), was, becomes, ct)).TryGetValue(out var done, out var failed))
        {
            return new FsResult<string>.Err(failed);
        }

        var now = ContactFile.Kept(done.Step.Contact!.Becomes!);
        var namesakes = spot.Others
            .Where(other => was is null && ContactParts.LabelOf(other.It).Equals(ContactParts.LabelOf(now), StringComparison.CurrentCultureIgnoreCase))
            .Select(other => $"{MountPoint}/{PathOf(spot.Of, other)}")
            .ToList();
        return new FsResult<string>.Ok(MailStanding.Joined(
            $"It is {MountPoint}/{PathOf(spot.Of, new IndexedContact(done.Step.Number, now))}.",
            done.Step.Contact.Becomes == becomes ? null : "Outlook has it otherwise than it was written: read it.",
            namesakes.Count == 0 ? null : $"There is another of that name: {string.Join(", ", namesakes)}.",
            UndoOf(spot.Of, done.Operation))!);
    }

    // One contact made, changed or removed.
    private async Task<FsResult<ContactDone>> ChangeContactAsync(ContactSpot spot, string label, string? was, string? becomes, CancellationToken ct)
    {
        var what = was is null ? "make" : becomes is null ? "remove" : "change";
        var operation = await filing.BeginAsync(
            _reader!, spot.Of.Id, $"{what} contact {label}", [MailStep.OfContact(spot.It?.Number ?? 0, was, becomes)], within: null, ct);
        return operation switch
        {
            null => Fail<ContactDone>(ToolError.Codes.NotFound, NoLongerLinked),
            _ when operation.Of(MailStepState.Done) == 1 => new FsResult<ContactDone>.Ok(
                new ContactDone(operation, (await filing.StepsAsync(_reader!, spot.Of.Id, operation.Number, ct))[0])),
            { EndedAt: null } => new FsResult<ContactDone>.Err(GoingOnWith(spot.Of, operation)),
            { StoppedBy: MailStop.SignInEnded } => SignInEnded<ContactDone>(spot.Of),
            _ when operation.Of(MailStepState.Asked) == 1 => Fail<ContactDone>(ToolError.Codes.TransientDependency,
                $"Outlook could not be reached, and whether it did {what} the contact '{label}' is not known: list "
                + $"{MountPoint}/{spot.Of.Directory}/{ContactsName} before trying again."),
            { StoppedBy: not null } => Fail<ContactDone>(ToolError.Codes.TransientDependency,
                $"Outlook could not be reached, so it did not {what} the contact '{label}'."),
            _ when operation.Of(MailStepState.Refused) == 1 => Fail<ContactDone>(ToolError.Codes.UnsupportedOperation,
                $"Outlook will not have the contact '{label}' so. Nothing was changed.",
                "It holds 3 emails, 3 chat_addresses, 2 home_phones and 2 work_phones at most: put the rest in notes."),
            _ => Fail<ContactDone>(ToolError.Codes.NotFound, $"The contact '{label}' was changed or removed by somebody meanwhile, and is left so.",
                "Read it again.")
        };
    }

    // The contact a path to be written names, as it is now, or the place of one still to be made.
    private async Task<FsResult<ContactSpot>> ContactSpotAsync(string path, CancellationToken ct)
    {
        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<ContactSpot>.Err(none);
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (linked.Mailboxes.FirstOrDefault(m => m.Directory.Equals(segments[0], StringComparison.OrdinalIgnoreCase)) is not { } mailbox)
        {
            return NotFound<ContactSpot>(path);
        }

        if (segments is not [_, _, var file] || !file.EndsWith(MailNames.ContactEnding, StringComparison.OrdinalIgnoreCase))
        {
            return Invalid<ContactSpot>(
                $"A contact is a file of its own, {MountPoint}/{mailbox.Directory}/{ContactsName}/<their name>{MailNames.ContactEnding}: '{path}' is none.");
        }

        if (!(await ContactsOfAsync(mailbox, anew: true, ct)).TryGetValue(out var here, out var failed))
        {
            return new FsResult<ContactSpot>.Err(failed);
        }

        return MailNames.ContactIn(file) is not { } number
            ? new FsResult<ContactSpot>.Ok(new ContactSpot(mailbox, MailNames.FolderNameOf(file[..^MailNames.ContactEnding.Length]), null, here.All))
            : here.All.FirstOrDefault(contact => contact.Number == number) is { } it
                ? new FsResult<ContactSpot>.Ok(new ContactSpot(mailbox, "", it, here.All))
                : Fail<ContactSpot>(ToolError.Codes.NotFound, $"There is no contact {MailNames.ContactKeyOf(number)} in {MountPoint}/{mailbox.Directory}.",
                    $"A new one is given its key: create {ContactsName}/<their name>{MailNames.ContactEnding}.");
    }

    private sealed record ContactsHere(IReadOnlyList<IndexedContact> All, string? Note);

    // Name: as its file is called. It: null for one still to be made.
    private sealed record ContactSpot(IndexedMailbox Of, string Name, IndexedContact? It, IReadOnlyList<IndexedContact> Others);

    private sealed record ContactDone(MailOperation Operation, MailStep Step);

    // Where a contact a script writes goes once all of it has come.
    private sealed class ContactPlace(MailFileSystem mail, string path) : IArrivalPlace
    {
        public string Key => path;

        public Task<ToolErrorResult?> RefusalAsync(BlobPart part, ReadOnlyMemory<byte> bytes, CancellationToken ct) =>
            Task.FromResult(part.Offset + bytes.Length <= MostContactBytes ? null
                : ToolError.Result(ToolError.Codes.InvalidArgument, $"No contact is over {MailPages.SizeOf(MostContactBytes)}."));

        public async Task<ToolErrorResult?> PlaceAsync(BlobPart part, string file, CancellationToken ct) =>
            TextFile.Of(await File.ReadAllBytesAsync(file, ct)) is not { } text ? ToolError.Result(ToolError.Codes.InvalidArgument, TextFile.NotText(part.Path))
            : (await mail.WriteContactAsync(path, text, part.Overwrite, ct)).TryGetValue(out _, out var refused) ? null
            : refused;

        public Task<FsResult<FsBlobWriteResult>> WriteAsync(BlobPart part, byte[] bytes, CancellationToken ct) =>
            Task.FromResult(Fail<FsBlobWriteResult>(ToolError.Codes.UnsupportedOperation,
                $"'{part.Path}' takes a file only from an agent that says which part of it is the last."));
    }
}