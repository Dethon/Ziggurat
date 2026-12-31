using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// One change asked of a provider.
[PublicAPI]
public abstract record MailChange(string Id)
{
    public sealed record Move(string Id, string FolderId) : MailChange(Id);

    // Null is the top of the mailbox.
    public sealed record MoveFolder(string Id, string? ParentId) : MailChange(Id);

    public sealed record RenameFolder(string Id, string Name) : MailChange(Id);

    // Null leaves a mark as it is.
    public sealed record Mark(string Id, bool? IsRead, bool? IsFlagged) : MailChange(Id);

    // Null for one that is not there: made then, or removed. Asked one at a time, of the provider's own (IMailContacts).
    public sealed record OfContact(string Id, MailContact? Was, MailContact? Becomes) : MailChange(Id);

    public sealed override string ToString() => GetType().Name;
}

// What came of it.
public enum MailChanged
{
    Done,

    // What was to be changed, or the folder it was to go to, is not there any more.
    Gone,
    FolderGone,

    // It was not made, and may be asked again.
    NotYet,

    // It was not made, and would not be if asked again.
    Refused,

    // It was asked, and nobody can say whether it was made.
    Unsure
}

// Kept as numbers, as MailStepState is: a new one goes last.
public enum MailAspect
{
    Folder,
    Read,
    Flagged,

    // Of a folder.
    Parent,
    Name,

    // All of one.
    Contact
}

// One thing of a message, of a folder or of a contact as it was and as it becomes. Number is the message's or the contact's,
// 0 for a contact not made yet, or the index's own of the folder; so is a folder one is put in, and a mark is 0 or 1. Turned
// round it is its undoing.
[PublicAPI]
public sealed record MailStep(int Number, MailAspect Of, int Was, int Becomes)
{
    // For a parent: the folder was not there, so it goes back to the deleted ones, and only while it is empty.
    public const int NotMade = 0;

    // For a parent: the folder is in no other.
    public const int AtTheTop = -1;

    // Of a name alone.
    public MailRenaming? Names { get; init; }

    // Of a contact alone.
    public ContactChange? Contact { get; init; }

    public MailStepState State { get; init; }

    public bool IsOfAFolder => Of is MailAspect.Parent or MailAspect.Name;

    public MailStep Undoing => new(Number, Of, Becomes, Was)
    {
        Names = Names is { } names ? new MailRenaming(names.Becomes, names.Was) : null,
        Contact = Contact is { } contact ? new ContactChange(contact.Becomes, contact.Was) : null
    };

    public static MailStep OfContact(int contact, string? was, string? becomes) =>
        new(contact, MailAspect.Contact, 0, 0) { Contact = new ContactChange(was, becomes) };

    public static MailStep Rename(int folder, string was, string becomes) =>
        new(folder, MailAspect.Name, 0, 0) { Names = new MailRenaming(was, becomes) };

    public override string ToString() => $"{nameof(MailStep)} {{ Number = {Number}, Of = {Of} }}";
}

[PublicAPI]
public sealed record MailRenaming(string Was, string Becomes)
{
    public override string ToString() => nameof(MailRenaming);
}

// A contact as its file holds it (ContactFile); null where it is not there.
[PublicAPI]
public sealed record ContactChange(string? Was, string? Becomes)
{
    public override string ToString() => nameof(ContactChange);
}

public enum MailStepState
{
    Waiting,

    // Asked of the provider, which has not said whether it was made.
    Asked,
    Done,

    // What it is about was no longer as the step has it, so it was left alone.
    ChangedSince,
    Gone,
    FolderGone,
    Refused
}

// Many steps made as one, and undone as one. Number is its own in its mailbox: its id is written from it. What is how a
// reader is told what it did.
[PublicAPI]
public sealed record MailOperation(int Number, string What, DateTimeOffset StartedAt)
{
    // Null while it goes on.
    public DateTimeOffset? EndedAt { get; init; }

    // Null where it came to its end.
    public MailStop? StoppedBy { get; init; }

    public required IReadOnlyDictionary<MailStepState, int> Steps { get; init; }

    public int Of(MailStepState state) => Steps.GetValueOrDefault(state);

    public override string ToString() => $"{nameof(MailOperation)} {{ Number = {Number} }}";
}

// What came of asking for an undo.
[PublicAPI]
public abstract record MailUndoing
{
    public sealed record Begun(MailOperation Operation) : MailUndoing;

    public sealed record NothingWasDone : MailUndoing;

    // What is where now could not be read in time, so nothing was put back.
    public sealed record NotRead : MailUndoing;

    public sealed record NotLinked : MailUndoing;
}

public enum MailStop
{
    // The provider would not make a folder.
    Refused,
    SignInEnded,
    ProviderAway,
    ServerRestarted,
    Failed,
    Asked
}