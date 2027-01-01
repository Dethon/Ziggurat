using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// What one message says, as its provider keeps it, and what came attached. MessageId is the message's own wherever mail
// goes, so its copy in another folder has the same; empty where it has none.
[PublicAPI]
public sealed record MailBody(string Id, string Content, bool IsHtml, string MessageId)
{
    public IReadOnlyList<MailAttachment> Attachments { get; init; } = [];

    // Nothing of a message is ever logged.
    public override string ToString() => $"{nameof(MailBody)} {{ IsHtml = {IsHtml} }}";
}

// Size is about what its bytes come to: the provider counts its name and its headers too. IsInline is a picture shown in the
// text, which the message is not marked as having attachments for.
[PublicAPI]
public sealed record MailAttachment(string Id, string Name, string MediaType, long Size, bool IsInline, MailAttachmentKind Kind)
{
    public override string ToString() => $"{nameof(MailAttachment)} {{ Kind = {Kind}, Size = {Size} }}";
}

public enum MailAttachmentKind
{
    File,

    // Another message, whole.
    Message,

    // Only where it is kept, elsewhere.
    Link
}

// What an attachment holds.
[PublicAPI]
public abstract record AttachmentContent
{
    public sealed record File(byte[] Bytes) : AttachmentContent;

    public sealed record Message(MailEnvelope Envelope, MailBody Body) : AttachmentContent;
}

// What a provider found, by its messages' ids. IsCut: it stops at a number of its own, and there may be more.
[PublicAPI]
public sealed record MailFound(IReadOnlyList<string> Ids, bool IsCut);