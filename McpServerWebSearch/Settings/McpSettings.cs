using Domain.Security;
using Domain.Tools.Web;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Browser;
using Infrastructure.Judgments;
using Infrastructure.Metrics;
using Mcp.Hosting;

namespace McpServerWebSearch.Settings;

public record McpSettings : IMcpHostSettings
{
    // This server's own credential, which its /mcp asks for (MCP__SHAREDSECRET).
    public McpGateSettings Mcp { get; init; } = new();

    // /mcp and the pages people open answer on listeners of their own, so no proxy route can
    // reach the one by naming the other.
    public ListenerConfiguration Listeners { get; init; } = new();

    // Brave's address. Its key is each calling household's own, in its keys section.
    public BraveSearchConfiguration BraveSearch { get; init; } = new();

    // Where the accounts service answers that key: on a tunnel, this server's accounts back-call.
    public AccountsClientConfig Accounts { get; init; } = new();

    public CapSolverConfiguration? CapSolver { get; init; }
    public CamoufoxConfiguration? Camoufox { get; init; }
    public BrowsingConfiguration Browsing { get; init; } = new();

    // The /web mount: where a page's download waits to be copied out, and a file for a page waits to be given.
    public FilesConfiguration Files { get; init; } = new();

    // The login handoff's link and lifetimes.
    public HandoffConfiguration Handoff { get; init; } = new();

    // Remembered logins: the key their records are sealed with, and how soon after use a person's
    // context is saved again.
    public LoginsConfiguration Logins { get; init; } = new();

    // Metrics ride this connection — one event per overlay the browser met — and so do the login
    // handoff's one-time links and each person's remembered logins, sealed. Page images still cross
    // to Redis at the agent's bridge, never here.
    public string RedisConnectionString { get; init; } = "redis:6379";

    // Where metrics go instead, when set: a household's web search keeps its logins and links in
    // its own site's Redis and posts its events on its metrics back-call (METRICS__URL).
    public MetricsFeedConfig Metrics { get; init; } = new();

    // Jev, the hosted judge this server asks which of a wall's buttons closes it. It is asked
    // through OpenRouter, so the key is OPENROUTER__APIKEY, the same line the agent reads; empty
    // means the judgment is off, never a startup failure.
    public OpenRouterKey OpenRouter { get; init; } = new();
    public TypeSafeOptions TypeSafe { get; init; } = new();

    // The modal judgment's tunables (Domain's ModalJudgmentSettings), beside the judge they tune.
    public ModalJudgmentSettings Judgment { get; init; } = new();
}

public record ListenerConfiguration
{
    // The deployment's own network dials this one: the agent's calls, nothing a browser sends.
    public int Mcp { get; init; } = 8080;

    // The proxy routes /browse/* here and nowhere else of this server's.
    public int Pages { get; init; } = 8081;
}

// Generic tunables of the browse session pool — settings in this server's own appsettings.json,
// never a compose entry.
public record BrowsingConfiguration
{
    // How many tabs one browse session keeps alive; the least-recently-touched dies at the cap.
    public int TabCap { get; init; } = 3;

    // The session's one idle clock, refreshed by every routed call.
    public int SessionIdleTimeoutMinutes { get; init; } = 30;

    // How long one call may hold a tab before its page is taken for hung and closed.
    public int WorkDeadlineMinutes { get; init; } = 10;

    // The IANA timezone pages see: where the deployment's address is.
    public string TimeZone { get; init; } = PlaywrightWebBrowser.DefaultTimeZone;
}

public record FilesConfiguration
{
    // On the container's own disk: what waits here is on its way somewhere, and a new container starts empty.
    public string Path { get; init; } = "/tmp/web-files";

    // The most one conversation's files may take together; a download or a copy past it is refused.
    public int MaxAreaMegabytes { get; init; } = 200;

    // How long after its last write a conversation's files are kept.
    public int KeepHours { get; init; } = 24;

    // How long an action waits for a file the page is handing over before stopping it.
    public int DownloadSeconds { get; init; } = 60;
}

public record HandoffConfiguration
{
    // Where people reach this server's /browse pages: the assistants host, behind Caddy. Per
    // deployment, a compose entry; empty is the handoff off.
    public string PublicBaseUrl { get; init; } = "";

    // How long a handoff link can be opened, and how long the view lives once it is.
    public int TicketMinutes { get; init; } = 10;
    public int ViewMinutes { get; init; } = 30;
}

public record LoginsConfiguration
{
    // The base64 of 32 random bytes, from secrets (LOGINS__STATEKEY); empty is remembering off.
    public string StateKey { get; init; } = "";

    public int SaveDebounceSeconds { get; init; } = 5;

    // The most a person's storage state may take in their record. Past it every origin's
    // IndexedDB is left out, then localStorage; the cookies are always saved.
    public long MaxRecordBytes { get; init; } = 8 * 1024 * 1024;
}

public record BraveSearchConfiguration
{
    public string ApiUrl { get; init; } = "https://api.search.brave.com/res/v1/";
}

public record CapSolverConfiguration
{
    public required string ApiKey { get; init; }
}

public record CamoufoxConfiguration
{
    public required string WsEndpoint { get; init; }
}