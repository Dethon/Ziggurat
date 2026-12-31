using System.Text;
using System.Text.Json;
using Accounts.Configuration;
using Accounts.Store;
using Domain.Security.Sealing;

namespace Accounts.Mailboxes;

// What opens a mailbox, as it is kept: sealed with its household's data key for the one row it is on, so a blob
// copied onto another person's row, or another mailbox of the same person, does not open.
public sealed record OutlookSignIn(string RefreshToken, string AccessToken, DateTimeOffset AccessExpiresAt)
{
    public byte[] SealFor(Mailbox mailbox, SealingKey dataKey) =>
        dataKey.Seal(JsonSerializer.SerializeToUtf8Bytes(this), AssociatedData(mailbox));

    public static OutlookSignIn Open(Mailbox mailbox, SealingKey dataKey) =>
        mailbox.SignIn is { } blob && dataKey.Open(blob, AssociatedData(mailbox)) is { IsOpened: true } opened
            ? JsonSerializer.Deserialize<OutlookSignIn>(opened.Value)!
            : throw new HouseholdSecretsUnavailableException($"the sign-in of mailbox {mailbox.Id} does not open");

    public override string ToString() => nameof(OutlookSignIn);

    private static byte[] AssociatedData(Mailbox mailbox) =>
        Encoding.UTF8.GetBytes($"ziggurat:mailbox\n{mailbox.TenantId}\n{mailbox.UserId}\n{mailbox.Id}");
}