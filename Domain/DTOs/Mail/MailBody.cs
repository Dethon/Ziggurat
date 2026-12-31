using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// What one message says, as its provider keeps it. MessageId is the message's own wherever mail goes, so its copy in
// another folder has the same; empty where it has none.
[PublicAPI]
public sealed record MailBody(string Id, string Content, bool IsHtml, string MessageId)
{
    // Nothing of a message is ever logged.
    public override string ToString() => $"{nameof(MailBody)} {{ IsHtml = {IsHtml} }}";
}