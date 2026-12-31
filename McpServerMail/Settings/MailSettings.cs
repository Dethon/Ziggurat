using Domain.Security;
using Infrastructure.Clients.Accounts;
using Mcp.Hosting;

namespace McpServerMail.Settings;

public record MailSettings : IMcpHostSettings
{
    // This server's own credential, which its /mcp asks for (MCP__SHAREDSECRET) and it asks the accounts service with.
    public McpGateSettings Mcp { get; init; } = new();

    // Who linked which mailbox, a way into each, and a household's zone.
    public AccountsClientConfig Accounts { get; init; } = new();

    // The index, in the server's own volume. Its directory is created on first start.
    public string DatabasePath { get; init; } = "/data/mail.db";

    public OutlookSettings Outlook { get; init; } = new();

    public UpkeepSettings Upkeep { get; init; } = new();
}

public record OutlookSettings
{
    public string GraphUrl { get; init; } = "https://graph.microsoft.com/v1.0/";

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);

    // Messages asked for in one page of a folder's changes. Outlook answers 512 at most, whatever is asked (2026-12-31).
    public int PageSize { get; init; } = 500;
}

public record UpkeepSettings
{
    // How often every mailbox linked anywhere is gone over: a new one begins its first copy, one unlinked is forgotten.
    public TimeSpan Every { get; init; } = TimeSpan.FromMinutes(1);

    // How old the list of who linked what may be when a person asks.
    public TimeSpan LinkedAge { get; init; } = TimeSpan.FromSeconds(5);

    // The most a person's question waits for a mailbox nothing is known of yet.
    public TimeSpan FirstAnswer { get; init; } = TimeSpan.FromSeconds(15);

    // Mailboxes copied for the first time at once.
    public int CopiesAtOnce { get; init; } = 4;
}