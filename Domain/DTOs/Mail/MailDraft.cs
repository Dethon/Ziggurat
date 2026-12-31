using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// A message not sent yet, as its provider has it. Version is another after any change to it, by whoever makes it.
[PublicAPI]
public sealed record MailDraft(MailEnvelope Envelope, string Version, string FolderId)
{
    public IReadOnlyList<MailAddress> Bcc { get; init; } = [];

    // Its text and whatever it quotes, whole.
    public string Html { get; init; } = "";

    public override string ToString() => nameof(MailDraft);
}

// What of a draft is written: null leaves a part of it as it is.
[PublicAPI]
public sealed record DraftParts
{
    public IReadOnlyList<MailAddress>? To { get; init; }
    public IReadOnlyList<MailAddress>? Cc { get; init; }
    public IReadOnlyList<MailAddress>? Bcc { get; init; }
    public string? Subject { get; init; }
    public string? Html { get; init; }

    public override string ToString() => nameof(DraftParts);
}

public enum DraftEnd
{
    Done,

    // It is no draft any more: sent, thrown away or erased.
    Gone,

    // It is not as it was read, so it was left as somebody has it now.
    Changed,

    // Its provider will not have it so.
    Refused
}

// Draft: as it is now, where it was done.
[PublicAPI]
public sealed record DraftAnswer(DraftEnd End, MailDraft? Draft = null);

// A file as it is put into a draft.
[PublicAPI]
public sealed record DraftAttachment(string Name, string MediaType, byte[] Bytes)
{
    public override string ToString() => $"{nameof(DraftAttachment)} {{ MediaType = {MediaType}, Size = {Bytes.Length} }}";
}

// A draft begun here, by the name it was given, and the message it is. Answers: the number of the one it replies to.
// Written tells what was last written here from anything else, and is another after each time it is written.
[PublicAPI]
public sealed record KeptDraft(string Name, IndexedMessage It, int? Answers, string Written)
{
    public override string ToString() => $"{nameof(KeptDraft)} {{ It = {It} }}";
}