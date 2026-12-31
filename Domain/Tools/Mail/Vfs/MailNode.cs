using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Vfs;

// What a path under /mail names.
internal abstract record MailNode
{
    private MailNode()
    {
    }

    public virtual bool IsDirectory => true;

    public sealed record Root : MailNode;

    public sealed record Readme : MailNode
    {
        public override bool IsDirectory => false;
    }

    public sealed record Mailbox(IndexedMailbox Of) : MailNode;

    public sealed record MessagesTable(IndexedMailbox Of) : MailNode
    {
        public override bool IsDirectory => false;
    }

    public sealed record Folders(IndexedMailbox Of) : MailNode;

    public sealed record Folder(IndexedMailbox Of, MailPlace Place) : MailNode;

    public sealed record Message(IndexedMailbox Of, MailPlace Place, IndexedMessage It) : MailNode;

    // `Within`: where it is in the message's directory.
    public abstract record InAMessage(Message Holding, string Within) : MailNode
    {
        public override bool IsDirectory => false;
    }

    // One of the files its directory holds of what it says.
    public sealed record MessageFile(Message Holding, string Name) : InAMessage(Holding, Name);

    public sealed record Attachments(Message Holding) : MailNode
    {
        public const string Name = "attachments";
    }

    public sealed record Attachment(Message Holding, AttachedFile File) : InAMessage(Holding, $"{Attachments.Name}/{File.Name}");
}