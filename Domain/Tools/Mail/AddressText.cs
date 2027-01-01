using Domain.DTOs.Mail;
using NetAddress = System.Net.Mail.MailAddress;

namespace Domain.Tools.Mail;

// Mail addresses as a file here holds them: `name@example.com` or `Name <name@example.com>`.
public static class AddressText
{
    // Null for what is none. Outlook takes any words for an address and says nothing, so that is told here.
    public static MailAddress? Of(string written) =>
        NetAddress.TryCreate(written is ['"', .., '"'] or ['\'', .., '\''] ? written[1..^1] : written, out var address)
        && address.Host.Trim('.').Contains('.') && !address.Address.Any(char.IsWhiteSpace)
        // `ana garcia@example.com` is no name and address, but one address with a blank in it.
        && (address.DisplayName.Length == 0 || written.Contains('<'))
        && Uri.CheckHostName(address.Host) == UriHostNameType.Dns
            ? new MailAddress(address.DisplayName, address.Address)
            : null;

    public static string Written(IReadOnlyList<MailAddress> addresses) => string.Join(", ", addresses.Select(address =>
        address.Name.Length == 0 || address.Name.Equals(address.Address, StringComparison.OrdinalIgnoreCase) ? address.Address
        : address.Name.AsSpan().ContainsAny(",;<>\"@()[]:\\") ? $"\"{address.Name.Replace("\\", "").Replace("\"", "'")}\" <{address.Address}>"
        : $"{address.Name} <{address.Address}>"));
}