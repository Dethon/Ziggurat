using Domain.DTOs;
using Domain.Security;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Transcription;
using Infrastructure.Clients.Voice;
using Mcp.Hosting;

namespace McpChannelTelegram.Settings;

public record ChannelSettings : IMcpHostSettings
{
    // This server's own credential, which its /mcp asks for (MCP__SHAREDSECRET).
    public McpGateSettings Mcp { get; init; } = new();

    public BotSettings Bots { get; init; } = new();

    // The accounts service, asked with this server's own credential (Mcp:SharedSecret) whose account
    // each sender's numeric Telegram id is linked to, and the ways in the bot redeems.
    public AccountsClientConfig Accounts { get; init; } = new();

    public LinkCacheSettings LinkCache { get; init; } = new();

    public QuestionSettings Questions { get; init; } = new();

    // The metric sink, which agent each chat picked, and who waived the approvals of which conversation. No file
    // is kept: a Telegram file id is the store.
    public string RedisConnectionString { get; init; } = "redis:6379";

    // The deployment's retention policy, read from Domain's retention.json like every host's: a waiver lives as
    // long as its conversation would.
    public RetentionSettings Retention { get; init; } = new();
    public DictationSettings Dictation { get; init; } = new();

    // Where a voice note is read: its sender's household's voice server.
    public HouseholdSpeechSettings VoiceHub { get; init; } = new();
}

// How long the bot believes what the accounts service said about a sender or a group. A link rarely
// changes, so an answer naming somebody is kept for minutes; a refusal only for seconds, so somebody
// linked a moment ago is let in at once while a stranger's every message still costs no request.
public record LinkCacheSettings
{
    public TimeSpan Linked { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan Unlinked { get; init; } = TimeSpan.FromSeconds(5);
}

// How long the model's question waits for its person before the call is answered with nobody: long
// enough for somebody who left a task running, and not an approval's two minutes.
public record QuestionSettings
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
}

// The bots this server polls. The shared bot is the deployment's and serves every household (its
// token a secret; empty runs none); every household's own bots are its configuration's, read across
// households this often. The reader keeps that answer for a minute and drops it the moment any
// household's keys are saved, so asking often costs nothing and a saved bot starts within moments.
public record BotSettings
{
    public string SharedToken { get; init; } = "";
    public TimeSpan Refresh { get; init; } = TimeSpan.FromSeconds(5);
}

// What only Telegram needs on top of the shared chat settings: the gibberish gate the satellites
// already use — whisper answers a recording of nothing with a plausible sentence it has seen in a
// thousand subtitle files. A null signal fails open.
public record DictationSettings : ChatDictationSettings
{
    public double AvgLogProbThreshold { get; init; } = -1.0;
    public double NoSpeechProbThreshold { get; init; } = 0.6;
}