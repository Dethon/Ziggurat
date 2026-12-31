using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Tools.Mail;
using Domain.Tools.Mail.Drafting;

namespace Domain.Contracts;

// The drafts begun here. Each is one of the mailbox's own, which its person can finish and send where they read their mail;
// what they change there is theirs, and is not written over. Throws what a provider throws (IMailProvider).
public interface IMailDrafts
{
    long MostFileBytes(Account owner, IndexedMailbox mailbox);

    // Newest first: those that are drafts still, thrown away or not.
    Task<IReadOnlyList<KeptDraft>> AllAsync(Account owner, string mailboxId, CancellationToken ct);

    Task<WrittenDraft> ReadAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, CancellationToken ct);

    // `answered`: the message `what` replies to.
    Task<WrittenDraft> BeginAsync(
        Account owner, IndexedMailbox mailbox, string name, DraftFile what, IndexedMessage? answered, CancellationToken ct);

    // `asRead`: what `what` was made from, where it was; the draft is Changed where it is another by now.
    Task<WrittenDraft> WriteAsync(
        Account owner, IndexedMailbox mailbox, KeptDraft draft, DraftFile what, WrittenDraft? asRead, CancellationToken ct);

    // `instead`: the file it takes the place of.
    Task<ChangeEnd> AttachAsync(
        Account owner, IndexedMailbox mailbox, KeptDraft draft, string name, byte[] bytes, AttachedFile? instead, CancellationToken ct);

    Task<ChangeEnd> DetachAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, AttachedFile file, CancellationToken ct);

    // All that would go if it were sent now. Null where it is a draft no more.
    Task<DraftToSend?> ToSendAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, CancellationToken ct);

    // `seal`: of what its person said yes to. Changed where it is another by now, and nothing was sent. Once begun it is not
    // called off, or it could go with nobody told.
    Task<DraftSending> SendAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, string seal, CancellationToken ct);
}

// Quoted: how much of the message it answers goes under it, in letters. Seal: another where anything of it is.
public sealed record DraftToSend(DraftFile File, IReadOnlyList<MailAttachment> Files, int Quoted, string Seal)
{
    public override string ToString() => nameof(DraftToSend);
}

// What came of a draft, and how it is now. IsTheirs: its person changed it since it was written here.
public sealed record WrittenDraft(ChangeEnd End, DraftFile? File = null)
{
    public string Version { get; init; } = "";
    public bool IsTheirs { get; init; }

    public override string ToString() => $"{nameof(WrittenDraft)} {{ End = {End} }}";
}