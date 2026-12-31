using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// One change asked of a provider.
[PublicAPI]
public abstract record MailChange(string Id)
{
    public sealed record Move(string Id, string FolderId) : MailChange(Id);

    // Null leaves a mark as it is.
    public sealed record Mark(string Id, bool? IsRead, bool? IsFlagged) : MailChange(Id);

    public sealed override string ToString() => GetType().Name;
}

// What came of it.
public enum MailChanged
{
    Done,

    // The message, or the folder it was to go to, is not there any more.
    MessageGone,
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
    Flagged
}

// One thing of one message as it was and as it becomes: a folder by the index's own number of it, a mark as 0 or 1. Turned
// round it is its undoing.
[PublicAPI]
public sealed record MailStep(int Number, MailAspect Of, int Was, int Becomes)
{
    public MailStepState State { get; init; }
}

public enum MailStepState
{
    Waiting,

    // Asked of the provider, which has not said whether it was made.
    Asked,
    Done,

    // The message was no longer as the step has it, so it was left alone.
    ChangedSince,
    MessageGone,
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
    SignInEnded,
    ProviderAway,
    ServerRestarted,
    Failed,
    Asked
}