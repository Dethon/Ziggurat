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

    // One of the mailbox's action files, which runs and is never opened.
    public sealed record Action(IndexedMailbox Of, string Name) : MailNode
    {
        public override bool IsDirectory => false;
    }

    public sealed record Operations(IndexedMailbox Of) : MailNode;

    public sealed record Operation(IndexedMailbox Of, MailOperation It) : MailNode
    {
        public override bool IsDirectory => false;
    }

    public sealed record Folders(IndexedMailbox Of) : MailNode;

    public sealed record Folder(IndexedMailbox Of, MailPlace Place) : MailNode;

    // The mailbox's drafts that were begun here.
    public sealed record Drafts(IndexedMailbox Of) : MailNode;

    public sealed record Message(IndexedMailbox Of, MailPlace Place, IndexedMessage It) : MailNode
    {
        // Reached among the drafts: its directory is the draft's then, by this name.
        public KeptDraft? Written { get; init; }
    }

    // The rules its provider runs on what arrives in the inbox.
    public sealed record Rules(IndexedMailbox Of) : MailNode;

    // `Name`: of its file.
    public sealed record Rule(IndexedMailbox Of, string Name, MailRule It) : MailNode
    {
        public override bool IsDirectory => false;
    }

    public sealed record Contacts(IndexedMailbox Of) : MailNode;

    public sealed record Contact(IndexedMailbox Of, IndexedContact It) : MailNode
    {
        public override bool IsDirectory => false;
    }

    // A draft's own action file.
    public sealed record Send(Message Holding) : MailNode
    {
        public const string Name = "send";

        public override bool IsDirectory => false;
    }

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