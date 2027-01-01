using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// What the accounts service, which keeps every mailbox's sign-in, and the mail server, which alone may borrow
// one, say to each other. The mail server names the person: it also reads mailboxes on a clock, with no call
// behind it to prove one.
public static class MailboxProtocol
{
    private const string Prefix = "/accounts/internal/mailboxes/";

    // Every linked mailbox, asked with an empty body and answered a LinkedMailboxes.
    public const string Linked = Prefix + "linked";

    // A way into one mailbox, asked with a MailboxAccessQuery: a MailboxAccess, a MailboxRefused (404), or a 503
    // while its provider cannot be asked.
    public const string Access = Prefix + "access";
}

public static class MailProviders
{
    public const string Outlook = "outlook";
}

[PublicAPI]
public sealed record LinkedMailboxes(IReadOnlyList<LinkedMailbox> Mailboxes);

// Ended: its provider ended the sign-in, and only its person linking it again mends that. Stopped: its person is
// disabled or their household suspended, so nothing runs for them and nothing kept of the mailbox is deleted.
[PublicAPI]
public sealed record LinkedMailbox(
    string Id, string HouseholdId, string UserId, string Provider, string Address, bool Ended = false, bool Stopped = false)
{
    public override string ToString() => $"{nameof(LinkedMailbox)} {{ Id = {Id}, Provider = {Provider} }}";
}

// Refused is the fingerprint of a token the provider refused, where another is asked for in its place.
[PublicAPI]
public sealed record MailboxAccessQuery(string HouseholdId, string UserId, string MailboxId, string? Refused = null);

// What opens the mailbox, by its provider: Outlook is lent a token, and a later provider may lend something else.
[PublicAPI]
public sealed record MailboxAccess(string Provider)
{
    public MailboxToken? Token { get; init; }
}

// For how long it is still good, and not until when, since two hosts' clocks do not agree.
[PublicAPI]
public sealed record MailboxToken(string AccessToken, int ValidForSeconds)
{
    public static string FingerprintOf(string accessToken) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(accessToken)));

    public override string ToString() => $"{nameof(MailboxToken)} {{ ValidForSeconds = {ValidForSeconds} }}";
}

[PublicAPI]
public sealed record MailboxRefused(MailboxRefusal Reason);

[JsonConverter(typeof(JsonStringEnumConverter<MailboxRefusal>))]
public enum MailboxRefusal
{
    // The person has no such mailbox linked: another's is answered so too.
    NotLinked,
    Ended,
    Stopped
}