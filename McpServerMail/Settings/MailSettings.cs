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

    public FilingSettings Filing { get; init; } = new();
}

public record OutlookSettings
{
    public string GraphUrl { get; init; } = "https://graph.microsoft.com/v1.0/";

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);

    // Messages asked for in one page of a folder's changes. Outlook answers 512 at most, whatever is asked (2026-12-31).
    public int PageSize { get; init; } = 500;

    // The longest one question to Outlook waits, all in all, where it asks to be asked later. Past it the question fails.
    public TimeSpan MostWait { get; init; } = TimeSpan.FromMinutes(1);
}

public record UpkeepSettings
{
    // How often every mailbox linked anywhere is gone over: a new one begins its first copy, one unlinked is forgotten.
    public TimeSpan Every { get; init; } = TimeSpan.FromMinutes(1);

    // How old what is kept of a mailbox may be when its person asks, and when nobody does.
    public TimeSpan AskedAge { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan UnaskedAge { get; init; } = TimeSpan.FromMinutes(15);

    // How old the list of who linked what may be when a person asks.
    public TimeSpan LinkedAge { get; init; } = TimeSpan.FromSeconds(5);

    // The most a person's question waits for their mailboxes to be brought up to now.
    public TimeSpan AnswerWithin { get; init; } = TimeSpan.FromSeconds(15);

    // How long a message that left its mailbox is still known, so that its key says so.
    public TimeSpan LeftKept { get; init; } = TimeSpan.FromDays(30);

    // Mailboxes gone over at once, where nobody asks.
    public int MailboxesAtOnce { get; init; } = 4;
}

public record FilingSettings
{
    // The most messages one operation changes.
    public int MostMessages { get; init; } = 2000;

    // Asked of the provider between two looks at whether to go on. The mailbox is brought up to date by nobody meanwhile.
    public int AtOnce { get; init; } = 200;

    // How long an operation is waited for before it is answered as going on: less than the minute a sandbox command has.
    public TimeSpan AnswerWithin { get; init; } = TimeSpan.FromSeconds(45);

    // How long an operation is known, and can be undone.
    public TimeSpan Kept { get; init; } = TimeSpan.FromDays(30);

    // How often in a row a provider may leave everything it is asked undone before the operation stops.
    public int Tries { get; init; } = 3;
}