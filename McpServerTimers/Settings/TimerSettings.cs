using Domain.Security;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Topics;
using Mcp.Hosting;

namespace McpServerTimers.Settings;

public record TimerSettings : IMcpHostSettings
{
    // This server's own credential, which its /mcp asks for (MCP__SHAREDSECRET).
    public McpGateSettings Mcp { get; init; } = new();

    public VoiceHubSettings VoiceHub { get; init; } = new();

    // The agent, which knows what rings on people's channels.
    public AgentClientConfig Agent { get; init; } = new();

    // Where the accounts service answers, for the calling household's settings: a timer's firing time
    // is shown in its zone.
    public AccountsClientConfig Accounts { get; init; } = new();

    // Reuses the voice hub's announce secret (env Announce__Token) — the timers server calls the
    // hub's token-gated announce/dismiss/satellites endpoints.
    public AnnounceTokenSettings Announce { get; init; } = new();
}

public record VoiceHubSettings
{
    public string BaseUrl { get; init; } = "http://mcp-channel-voice:8080";
}

public record AnnounceTokenSettings
{
    public string Token { get; init; } = "";
}