using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// Somebody, or a company, among a mailbox's contacts. Id is the provider's own, empty for one not made yet. A part it has
// nothing in is not here.
[PublicAPI]
public sealed record MailContact(string Id)
{
    public IReadOnlyList<ContactPart> Parts { get; init; } = [];

    public IReadOnlyList<string> Of(string part) => Parts.FirstOrDefault(one => one.Name == part)?.Values ?? [];

    public override string ToString() => nameof(MailContact);
}

// One part of a contact (ContactParts) and what it says, as many times as it says something. A postal address says all of
// its own parts in their order, and nothing for those it has not.
[PublicAPI]
public sealed record ContactPart(string Name, IReadOnlyList<string> Values)
{
    public override string ToString() => $"{nameof(ContactPart)} {{ Name = {Name} }}";
}

// Contact: as whoever keeps it has it after a change; null where it was removed. Code: what they call a refusal.
[PublicAPI]
public sealed record ContactAnswer(ChangeEnd End, MailContact? Contact = null, string? Code = null);

// Number is the contact's own in its mailbox, never another's afterwards: its key is written from it (MailNames).
[PublicAPI]
public sealed record IndexedContact(int Number, MailContact It)
{
    public override string ToString() => $"{nameof(IndexedContact)} {{ Number = {Number} }}";
}

// ReadAt: when they were as they are here; null where they never were read. IsNow: they are so now.
[PublicAPI]
public sealed record KnownContacts(IReadOnlyList<IndexedContact> All, DateTimeOffset? ReadAt, bool IsNow);